using CodingAgent.Web.Ui;
using Bunit;
using Moq;
using Microsoft.AspNetCore.Components;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for RetentionDeliverySection (Settings → System → Retention &amp; delivery), which holds the
/// data retention and comment delivery settings of the former Advanced page.
/// </summary>
public class RetentionDeliverySectionComponentTests : BunitContext
{
    private readonly Mock<IUiSettingsClient> _mockStore;
    private PipelineConfiguration? _saved;

    public RetentionDeliverySectionComponentTests()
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

    private IRenderedComponent<RetentionDeliverySection> RenderSection(Action<(string, bool)>? onStatus = null) =>
        Render<RetentionDeliverySection>(p =>
        {
            p.Add(s => s.ConfigClient, _mockStore.Object);
            if (onStatus is not null)
                p.Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, onStatus));
        });

    private static async Task SaveAsync(IRenderedComponent<RetentionDeliverySection> cut)
    {
        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save Retention"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
    }

    [Fact]
    public void RendersItsTwoGroups_AndNothingFromTheOtherFormerAdvancedGroups()
    {
        var cut = RenderSection();

        Assert.Contains("Retention &amp; delivery", cut.Markup);
        Assert.Contains("Data Retention", cut.Markup);
        Assert.Contains("Comment Delivery", cut.Markup);
        Assert.DoesNotContain("Brain Repository", cut.Markup);
        Assert.DoesNotContain("Issue Images", cut.Markup);
    }

    [Fact]
    public void LoadsConfigValues()
    {
        _mockStore.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { PipelineRunRetentionCount = 300, FeedbackCommentOutboxMaxAttempts = 9 });

        var cut = RenderSection();

        var numberInputs = cut.FindAll("input[type='number']");
        Assert.Contains(numberInputs, i => i.GetAttribute("value") == "300");
        Assert.Contains(numberInputs, i => i.GetAttribute("value") == "9");
    }

    [Fact]
    public void DoesNotOfferTheRetiredDefaultAgentLabels()
    {
        // Spec 053 req 5.4: stack labels pick quality gates and reviewers only, so there is no global fallback.
        var cut = RenderSection();

        Assert.DoesNotContain("Default Required Agent Labels", cut.Markup);
    }

    [Fact]
    public void LegacyRetentionMinusOne_ShowsAsZero()
    {
        _mockStore.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { PipelineRunRetentionCount = -1, WorkItemRetentionCount = -1 });

        var cut = RenderSection();

        var runs = cut.Find($"[data-setting='{nameof(PipelineConfiguration.PipelineRunRetentionCount)}'] input");
        Assert.Equal("0", runs.GetAttribute("value"));
    }

    [Fact]
    public async Task Save_PersistsTheSettings()
    {
        _mockStore.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { WorkItemRetentionCount = 500, FeedbackCommentOutboxMaxAttempts = 7 });
        var cut = RenderSection();

        await SaveAsync(cut);

        Assert.NotNull(_saved);
        Assert.Equal(500, _saved.WorkItemRetentionCount);
        Assert.Equal(0, _saved.PipelineRunRetentionCount);
        Assert.Equal(7, _saved.FeedbackCommentOutboxMaxAttempts);
    }

    [Fact]
    public async Task Save_InvokesOnShowStatus_WithSuccess()
    {
        (string Message, bool IsError) status = default;
        var cut = RenderSection(v => status = v);

        await SaveAsync(cut);

        Assert.Contains("saved", status.Message);
        Assert.False(status.IsError);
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
