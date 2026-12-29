using Bunit;
using Moq;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for the SettingsModals component.
/// Tests the Related Providers modal and Configure Labels modal behavior.
/// </summary>
public class SettingsModalsComponentTests : BunitContext
{
    private readonly Mock<IUiProviderClient> _mockConfigClient;

    public SettingsModalsComponentTests()
    {
        _mockConfigClient = new Mock<IUiProviderClient>();
    }

    [Fact]
    public void SettingsModals_InitialRender_NoModalsVisible()
    {
        var component = RenderSettingsModals();

        Assert.DoesNotContain("modal-overlay", component.Markup);
        Assert.DoesNotContain("Create related connections", component.Markup);
        Assert.DoesNotContain("Repository Setup", component.Markup);
    }

    [Fact]
    public void SettingsModals_ShowRelatedProviders_NonGitHub_DoesNotShowModal()
    {
        var component = RenderSettingsModals();

        var savedConfig = new ProviderConfig
        {
            Id = "p-1",
            Kind = ProviderKind.Issue,
            ProviderType = "Jira", // Not GitHub
            DisplayName = "Jira Provider",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "org", [ProviderSettingKeys.Repo] = "repo" }
        };

        component.InvokeAsync(() => component.Instance.ShowRelatedProviders(savedConfig));

        Assert.DoesNotContain("modal-overlay", component.Markup);
    }

    [Fact]
    public void SettingsModals_ShowRelatedProviders_GitHub_ShowsModal()
    {
        var component = RenderSettingsModals();

        var savedConfig = new ProviderConfig
        {
            Id = "p-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.ClientId] = "123",
                [ProviderSettingKeys.InstallationId] = "456",
                [ProviderSettingKeys.PrivateKeyBase64] = "key",
                [ProviderSettingKeys.Owner] = "acme",
                [ProviderSettingKeys.Repo] = "webapp"
            }
        };

        component.InvokeAsync(() => component.Instance.ShowRelatedProviders(savedConfig));

        Assert.Contains("modal-overlay", component.Markup);
        Assert.Contains("Create related connections", component.Markup);
        Assert.Contains("acme/webapp", component.Markup);
    }

    [Fact]
    public void SettingsModals_ShowRelatedProviders_ExcludesSourceKind()
    {
        var component = RenderSettingsModals();

        var savedConfig = new ProviderConfig
        {
            Id = "p-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.Owner] = "acme",
                [ProviderSettingKeys.Repo] = "webapp"
            }
        };

        component.InvokeAsync(() => component.Instance.ShowRelatedProviders(savedConfig));

        Assert.Contains("Repository", component.Markup);
        Assert.Contains("CI connection", component.Markup);
    }

    [Fact]
    public void SettingsModals_ShowRelatedProviders_ExistingProviderForSameOwnerRepo_NotOffered()
    {
        var existingRepoProviders = new List<ProviderConfig>
        {
            new()
            {
                Id = "rp-1",
                Kind = ProviderKind.Repository,
                ProviderType = "GitHub",
                DisplayName = "Existing Repo",
                Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
            }
        };

        var component = RenderSettingsModals(repoProviders: existingRepoProviders);

        var savedConfig = new ProviderConfig
        {
            Id = "p-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
        };

        component.InvokeAsync(() => component.Instance.ShowRelatedProviders(savedConfig));

        Assert.Contains("CI connection", component.Markup);
    }

    [Fact]
    public void SettingsModals_ShowRelatedProviders_AllExist_DoesNotShowModal()
    {
        var existingRepoProviders = new List<ProviderConfig>
        {
            new()
            {
                Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub",
                DisplayName = "Repo", Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
            }
        };
        var existingPipelineProviders = new List<ProviderConfig>
        {
            new()
            {
                Id = "pp-1", Kind = ProviderKind.Pipeline, ProviderType = "GitHub",
                DisplayName = "Pipeline", Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
            }
        };

        var component = RenderSettingsModals(repoProviders: existingRepoProviders, pipelineProviders: existingPipelineProviders);

        var savedConfig = new ProviderConfig
        {
            Id = "p-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
        };

        component.InvokeAsync(() => component.Instance.ShowRelatedProviders(savedConfig));

        Assert.DoesNotContain("modal-overlay", component.Markup);
    }

    [Fact]
    public void SettingsModals_RelatedProvidersModal_HasAccessibilityAttributes()
    {
        var component = RenderSettingsModals();

        var savedConfig = new ProviderConfig
        {
            Id = "p-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
        };

        component.InvokeAsync(() => component.Instance.ShowRelatedProviders(savedConfig));

        Assert.Contains("role=\"dialog\"", component.Markup);
        Assert.Contains("aria-modal=\"true\"", component.Markup);
        Assert.Contains("aria-labelledby=\"related-providers-title\"", component.Markup);
    }

    [Fact]
    public void SettingsModals_RelatedProvidersModal_HasSkipButton()
    {
        var component = RenderSettingsModals();

        var savedConfig = new ProviderConfig
        {
            Id = "p-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
        };

        component.InvokeAsync(() => component.Instance.ShowRelatedProviders(savedConfig));

        Assert.Contains("Skip", component.Markup);
    }

    [Fact]
    public void SettingsModals_RelatedProvidersModal_HasCreateSelectedButton()
    {
        var component = RenderSettingsModals();

        var savedConfig = new ProviderConfig
        {
            Id = "p-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
        };

        component.InvokeAsync(() => component.Instance.ShowRelatedProviders(savedConfig));

        Assert.Contains("Create Selected", component.Markup);
    }

    [Fact]
    public async Task SettingsModals_ConfirmRelatedProviders_SavesConfigs()
    {
        _mockConfigClient.Setup(s => s.CopyProviderConfigAsync(It.IsAny<ProviderConfig>(), "p-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var component = RenderSettingsModals();

        var savedConfig = new ProviderConfig
        {
            Id = "p-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.Owner] = "acme",
                [ProviderSettingKeys.Repo] = "webapp",
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.ClientId] = "123",
                [ProviderSettingKeys.InstallationId] = "456",
                [ProviderSettingKeys.PrivateKeyBase64] = "key"
            }
        };

        await component.InvokeAsync(() => component.Instance.ShowRelatedProviders(savedConfig));

        // Click "Create Selected"
        var saveButton = component.Find(".btn-save");
        await saveButton.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // The new providers take the credentials of the provider they were created from.
        _mockConfigClient.Verify(s => s.CopyProviderConfigAsync(
            It.IsAny<ProviderConfig>(), "p-1", ProviderKind.Issue, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public void SettingsModals_ShowConfigureLabels_ShowsModal()
    {
        var component = RenderSettingsModals();

        var config = new ProviderConfig
        {
            Id = "ip-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
        };

        component.InvokeAsync(() => component.Instance.ShowConfigureLabels(config));

        Assert.Contains("Repository Setup", component.Markup);
        Assert.Contains("modal-overlay", component.Markup);
        Assert.Contains("Yes, configure", component.Markup);
        Assert.Contains("Skip", component.Markup);
    }

    [Fact]
    public async Task SettingsModals_ConfigureLabelsModal_HintNamesTheLabelsAPersonAdds()
    {
        var component = RenderSettingsModals();
        var config = new ProviderConfig
        {
            Id = "ip-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
        };

        await component.InvokeAsync(() => component.Instance.ShowConfigureLabels(config));

        Assert.Equal(
            "This creates the agent labels your pipelines need in the issue tracker. " +
            "You add labels such as agent:next or agent:rework to start work. " +
            "The pipeline sets the agent:state labels to show where it stands.",
            component.Find(".form-hint-icon").GetAttribute("title"));
    }

    [Fact]
    public void SettingsModals_ConfigureLabelsModal_HasAccessibilityAttributes()
    {
        var component = RenderSettingsModals();

        var config = new ProviderConfig
        {
            Id = "ip-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string>()
        };

        component.InvokeAsync(() => component.Instance.ShowConfigureLabels(config));

        Assert.Contains("role=\"dialog\"", component.Markup);
        Assert.Contains("aria-modal=\"true\"", component.Markup);
        Assert.Contains("aria-labelledby=\"configure-labels-title\"", component.Markup);
    }

    [Fact]
    public void SettingsModals_DismissConfigureLabels_HidesModal()
    {
        var component = RenderSettingsModals();

        var config = new ProviderConfig
        {
            Id = "ip-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string>()
        };

        component.InvokeAsync(() => component.Instance.ShowConfigureLabels(config));
        Assert.Contains("Repository Setup", component.Markup);

        // Click Skip to dismiss
        var skipButton = component.Find(".btn-cancel");
        skipButton.Click();

        Assert.DoesNotContain("Repository Setup", component.Markup);
    }

    [Fact]
    public async Task SettingsModals_ConfigureLabels_Failure_KeepsModalOpen()
    {
        _mockConfigClient
            .Setup(c => c.EnsureAgentLabelsAsync("ip-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var component = RenderSettingsModals();

        var config = new ProviderConfig
        {
            Id = "ip-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
        };

        await component.InvokeAsync(() => component.Instance.ShowConfigureLabels(config));

        // Click "Yes, configure"
        var confirmButton = component.Find(".btn-save");
        await confirmButton.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Modal should remain open with error message
        Assert.Contains("Repository Setup", component.Markup);
        Assert.Contains("Some labels could not be created", component.Markup);

        // Button should be re-enabled for retry
        var retryButton = component.Find(".btn-save");
        Assert.False(retryButton.HasAttribute("disabled"));
        Assert.Contains("Yes, configure", retryButton.TextContent);
    }

    [Fact]
    public async Task SettingsModals_ConfigureLabels_Success_DismissesModal()
    {
        _mockConfigClient
            .Setup(c => c.EnsureAgentLabelsAsync("ip-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var labelsConfiguredFired = false;
        var component = Render<SettingsModals>(parameters => parameters
            .Add(p => p.ProviderClient, _mockConfigClient.Object)
            .Add(p => p.IssueProviders, new List<ProviderConfig>())
            .Add(p => p.RepoProviders, new List<ProviderConfig>())
            .Add(p => p.PipelineProviders, new List<ProviderConfig>())
            .Add(p => p.OnLabelsConfigured, EventCallback.Factory.Create(this, () => labelsConfiguredFired = true)));

        var config = new ProviderConfig
        {
            Id = "ip-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My Issues",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" }
        };

        await component.InvokeAsync(() => component.Instance.ShowConfigureLabels(config));

        // Click "Yes, configure"
        var confirmButton = component.Find(".btn-save");
        await confirmButton.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Modal should be dismissed and callback fired
        Assert.DoesNotContain("Repository Setup", component.Markup);
        Assert.True(labelsConfiguredFired);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private IRenderedComponent<SettingsModals> RenderSettingsModals(
        List<ProviderConfig>? issueProviders = null,
        List<ProviderConfig>? repoProviders = null,
        List<ProviderConfig>? pipelineProviders = null)
    {
        return Render<SettingsModals>(parameters => parameters
            .Add(p => p.ProviderClient, _mockConfigClient.Object)
            .Add(p => p.IssueProviders, issueProviders ?? new List<ProviderConfig>())
            .Add(p => p.RepoProviders, repoProviders ?? new List<ProviderConfig>())
            .Add(p => p.PipelineProviders, pipelineProviders ?? new List<ProviderConfig>()));
    }
}
