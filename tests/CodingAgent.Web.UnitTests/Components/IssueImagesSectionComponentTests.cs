using CodingAgent.Web.Ui;
using Bunit;
using Moq;
using Microsoft.AspNetCore.Components;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for IssueImagesSection (Settings → System → Issue images), the image settings of the former
/// Advanced page.
/// </summary>
public class IssueImagesSectionComponentTests : BunitContext
{
    private readonly Mock<IUiSettingsClient> _mockStore;
    private PipelineConfiguration? _saved;

    public IssueImagesSectionComponentTests()
    {
        _mockStore = new Mock<IUiSettingsClient>();
        _mockStore.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());
        _mockStore.Setup(s => s.UpdatePipelineConfigAsync(It.IsAny<Func<PipelineConfiguration, PipelineConfiguration>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<PipelineConfiguration, PipelineConfiguration>, CancellationToken>((transform, _) =>
            {
                _saved = transform(new PipelineConfiguration());
                return Task.CompletedTask;
            });
    }

    private IRenderedComponent<IssueImagesSection> RenderSection(Action<(string, bool)>? onStatus = null) =>
        Render<IssueImagesSection>(p =>
        {
            p.Add(s => s.ConfigClient, _mockStore.Object);
            if (onStatus is not null)
                p.Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, onStatus));
        });

    private static async Task SaveAsync(IRenderedComponent<IssueImagesSection> cut)
    {
        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save Issue Image"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
    }

    [Fact]
    public void LoadsConfigValues_WithSizesInMegabytes()
    {
        _mockStore.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { MaxIssueImages = 12, MaxImageSizeBytes = 8 * 1_048_576 });

        var cut = RenderSection();

        Assert.Equal("12", cut.Find($"[data-setting='{nameof(PipelineConfiguration.MaxIssueImages)}'] input").GetAttribute("value"));
        Assert.Equal("8", cut.Find($"[data-setting='{nameof(PipelineConfiguration.MaxImageSizeBytes)}'] input").GetAttribute("value"));
    }

    [Fact]
    public void WhenDownloadIsOff_ShouldDisableTheOtherImageFields()
    {
        _mockStore.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { EnableIssueImageExtraction = false });

        var cut = RenderSection();

        Assert.True(cut.Find($"[data-setting='{nameof(PipelineConfiguration.EnableNativeImageParts)}'] input").HasAttribute("disabled"));
        Assert.True(cut.Find($"[data-setting='{nameof(PipelineConfiguration.MaxIssueImages)}'] input").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Save_PersistsTheSettings_WithSizesInBytes()
    {
        _mockStore.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { EnableNativeImageParts = false, MaxTotalImageSizeBytes = 30 * 1_048_576 });
        var cut = RenderSection();

        await SaveAsync(cut);

        Assert.NotNull(_saved);
        Assert.False(_saved.EnableNativeImageParts);
        Assert.Equal(30 * 1_048_576, _saved.MaxTotalImageSizeBytes);
    }

    [Fact]
    public async Task SaveFails_ShowsError()
    {
        _mockStore.Setup(s => s.UpdatePipelineConfigAsync(It.IsAny<Func<PipelineConfiguration, PipelineConfiguration>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("permission denied"));
        (string Message, bool IsError) status = default;
        var cut = RenderSection(v => status = v);

        await SaveAsync(cut);

        Assert.Contains("permission denied", status.Message);
        Assert.True(status.IsError);
    }
}
