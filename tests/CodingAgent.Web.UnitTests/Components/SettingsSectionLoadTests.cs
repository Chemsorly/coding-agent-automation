using AwesomeAssertions;
using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using Microsoft.AspNetCore.Components;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The settings sections that save all their fields show the form only once the stored settings are loaded, so a
/// failed or unfinished load can't be saved over the stored settings with the fields' defaults.
/// </summary>
public class SettingsSectionLoadTests : BunitContext
{
    private readonly Mock<IUiSettingsClient> _client = new();

    public static TheoryData<Type> Sections => new()
    {
        typeof(PipelineGeneralSection), typeof(PipelineLoopSection), typeof(PipelinePromptsSection), typeof(PipelineCiSection),
        typeof(PipelineCodeReviewSection), typeof(PipelineDecompositionSection), typeof(PipelineConsolidationSection),
        typeof(PipelineTriageSection), typeof(IssueImagesSection), typeof(RetentionDeliverySection),
    };

    private IRenderedComponent<DynamicComponent> RenderSection(Type section)
    {
        IDictionary<string, object> parameters = new Dictionary<string, object> { ["ConfigClient"] = _client.Object };
        return Render<DynamicComponent>(p => p.Add(c => c.Type, section).Add(c => c.Parameters, parameters));
    }

    [Theory, MemberData(nameof(Sections))]
    public void FailedLoad_ShowsTheErrorAndNoSaveButton(Type section)
    {
        _client.Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var cut = RenderSection(section);

        cut.Find("[data-testid='settings-load-error']").TextContent.Should().Be("Failed to load the settings: boom");
        cut.FindAll("button.btn-save").Should().BeEmpty();
    }

    [Theory, MemberData(nameof(Sections))]
    public void PendingLoad_ShowsNoSaveButtonUntilTheLoadEnds(Type section)
    {
        var pending = new TaskCompletionSource<PipelineConfiguration>();
        _client.Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>())).Returns(pending.Task);

        var cut = RenderSection(section);

        cut.Markup.Should().Contain("Loading…");
        cut.FindAll("button.btn-save").Should().BeEmpty();

        pending.SetResult(new PipelineConfiguration());

        cut.WaitForAssertion(() => cut.FindAll("button.btn-save").Should().ContainSingle(), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void TimedOutLoad_ShowsTheError()
    {
        _client.Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The request timed out."));

        var cut = RenderSection(typeof(PipelineGeneralSection));

        cut.Find("[data-testid='settings-load-error']").TextContent.Should()
            .Be("Failed to load the settings: The request timed out.");
        cut.FindAll("button.btn-save").Should().BeEmpty();
    }
}
