using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.JSInterop;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The refactoring scan dialog of the Consolidation page and the repository page (issue #5059). The test host keeps
/// the dialog open after a confirm or a cancel, so every further click reaches the dialog itself.
/// </summary>
public sealed class RefactoringScanDialogTests : BunitContext
{
    private const string TemplateId = "t1";
    private const string Parameters = ".refactoring-modal-params";
    private const string StartButton = ".modal-card button.btn-save";
    private const string CouldNotLoad = "The run parameters could not be loaded.";
    private const string FocusCall = "Blazor._internal.domWrapper.focus";

    private readonly Mock<IUiConsolidationClient> _api = new();
    private readonly FakeLogger<RefactoringScanDialog> _logger = new();
    private readonly List<(bool AutoDispatch, RefactoringScanFocus Focus)> _confirmed = [];
    private int _cancelled;

    public RefactoringScanDialogTests()
    {
        Services.AddSingleton(_api.Object);
        Services.AddSingleton<ILogger<RefactoringScanDialog>>(_logger);
    }

    private IRenderedComponent<RefactoringScanDialog> RenderDialog() => Render<RefactoringScanDialog>(p => p
        .Add(x => x.TemplateId, TemplateId)
        .Add(x => x.TemplateName, "DotNet Repo")
        .Add(x => x.OnConfirm, choice => _confirmed.Add(choice))
        .Add(x => x.OnCancel, () => _cancelled++));

    private Moq.Language.Flow.ISetup<IUiConsolidationClient, Task<UiRefactoringScanSettings>> SetupSettings() =>
        _api.Setup(a => a.GetRefactoringScanSettingsAsync(TemplateId, It.IsAny<CancellationToken>()));

    [Fact]
    public void Shows_TheTitleTheTemplateTheLabelsAndTheFocusChoices()
    {
        var cut = RenderDialog();

        var card = cut.Find(".modal-overlay > .modal-card");
        card.GetAttribute("role").Should().Be("dialog");
        card.GetAttribute("aria-modal").Should().Be("true");
        card.GetAttribute("aria-labelledby").Should().Be("refactoring-modal-title");
        cut.Find("h3#refactoring-modal-title").TextContent.Should().Be("Trigger Refactoring Scan");
        cut.Find(".modal-description strong").TextContent.Should().Be("DotNet Repo");
        cut.Find(".label-badge-static").TextContent.Should().Be("agent:generated");
        cut.Find(".label-badge-optional").TextContent.Should().Be("agent:next");
        cut.Find("input[type='checkbox']").HasAttribute("checked").Should().BeFalse();

        var focus = cut.Find("select[data-testid='refactoring-focus']");
        focus.Id.Should().Be("refactoring-focus");
        focus.GetAttribute("value").Should().Be("All");
        cut.Find("label[for='refactoring-focus']").TextContent.Should().Be("Focus");
        cut.FindAll("select option").Select(o => (o.GetAttribute("value"), o.TextContent)).Should().Equal(
            ("All", "All — every category"),
            ("Structure", "Structure — duplication, structural drift, complexity, over-engineering"),
            ("Correctness", "Correctness — bugs, dead code, TODOs, stale documentation"),
            ("Design", "Design — naming, primitive obsession"),
            ("Tests", "Tests — untested code (runs the tests with coverage)"));

        cut.Find(StartButton).TextContent.Should().Be("Start Scan");
        cut.Find(".modal-card button.btn-cancel").TextContent.Should().Be("Cancel");
    }

    [Fact]
    public void AsksForTheRunParametersOfItsTemplate_Once_WithACancellableToken()
    {
        var cut = RenderDialog();
        cut.Find("input[type='checkbox']").Change(true); // a further render asks for nothing

        _api.Verify(a => a.GetRefactoringScanSettingsAsync(TemplateId, It.Is<CancellationToken>(t => t.CanBeCanceled)), Times.Once);
        _api.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true, true, false, "Disabled")]
    [InlineData(true, false, true, "Enabled")]
    [InlineData(false, true, false, "Disabled")]
    [InlineData(false, false, true, "Enabled")]
    public void ShowsTheRunParameters_AndWhichOfThemTheProjectOverrides(
        bool maxOverridden, bool reviewOverridden, bool reviewEnabled, string review)
    {
        SetupSettings().ReturnsAsync(new UiRefactoringScanSettings(7, maxOverridden, 30, reviewEnabled, reviewOverridden));

        var cut = RenderDialog();

        var rows = cut.FindAll(".refactoring-modal-param");
        rows.Select(r => r.QuerySelector(".refactoring-modal-param-label")!.TextContent)
            .Should().Equal("Max issues:", "Hotspot lookback:", "Adversarial review:");
        rows.Select(r => r.QuerySelector(".refactoring-modal-param-value")!.TextContent)
            .Should().Equal("7", "30 days", review);
        rows.Select(r => r.QuerySelector(".refactoring-modal-param-override")?.TextContent).Should().Equal(
            maxOverridden ? "project override" : null, null, reviewOverridden ? "project override" : null);
        cut.Find(Parameters).TextContent.Should().NotContain("Loading").And.NotContain(CouldNotLoad);
    }

    [Fact]
    public async Task WhileTheRunParametersLoad_SaysSo_AndShowsThemWhenTheyArrive()
    {
        var answer = new TaskCompletionSource<UiRefactoringScanSettings>();
        SetupSettings().Returns(answer.Task);

        var cut = RenderDialog();

        cut.Find(Parameters).TextContent.Trim().Should().Be("Loading…");
        cut.FindAll(".refactoring-modal-param").Should().BeEmpty();

        await cut.InvokeAsync(() => answer.SetResult(new UiRefactoringScanSettings(7, false, 30, false, false)));

        cut.WaitForAssertion(() => cut.FindAll(".refactoring-modal-param-value").Should().HaveCount(3));
    }

    [Fact]
    public void WhileTheRunParametersLoad_TheScanCanBeStarted()
    {
        SetupSettings().Returns(new TaskCompletionSource<UiRefactoringScanSettings>().Task);
        var cut = RenderDialog();

        cut.Find(StartButton).Click();

        _confirmed.Should().Equal((false, RefactoringScanFocus.All));
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))] // a 403: an operator of the project without a global role
    [InlineData(typeof(TaskCanceledException))] // a timeout, while the dialog is still open
    [InlineData(typeof(InvalidOperationException))]
    public void WhenTheRunParametersCannotBeLoaded_SaysSo_ShowsNoValues_AndTheScanCanBeStarted(Type failureType)
    {
        var failure = (Exception)Activator.CreateInstance(failureType, "boom")!;
        SetupSettings().ThrowsAsync(failure);

        var cut = RenderDialog();

        cut.Find(Parameters).TextContent.Trim().Should().Be(CouldNotLoad);
        cut.FindAll(".refactoring-modal-param, .refactoring-modal-param-value, .refactoring-modal-param-override").Should().BeEmpty();
        cut.Find(StartButton).Click();
        _confirmed.Should().Equal((false, RefactoringScanFocus.All));
        var warning = _logger.Collector.GetSnapshot().Should().ContainSingle().Which;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Exception.Should().BeSameAs(failure);
        warning.Message.Should().Contain(TemplateId);
    }

    [Fact]
    public void WhenTheApiAnswersNoRunParameters_SaysTheyCouldNotBeLoaded()
    {
        var cut = RenderDialog(); // the client without a setup answers null

        cut.Find(Parameters).TextContent.Trim().Should().Be(CouldNotLoad);
        cut.FindAll(".refactoring-modal-param").Should().BeEmpty();
    }

    [Fact]
    public async Task ClosedWhileLoading_CancelsTheRequest_AndLogsNothing()
    {
        var requested = CancellationToken.None;
        _api.Setup(a => a.GetRefactoringScanSettingsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken ct) =>
            {
                requested = ct;
                var answer = new TaskCompletionSource<UiRefactoringScanSettings>();
                ct.Register(() => answer.TrySetCanceled(ct));
                return answer.Task;
            });
        RenderDialog();
        requested.IsCancellationRequested.Should().BeFalse();

        await DisposeComponentsAsync();
        await Renderer.Dispatcher.InvokeAsync(() => { }); // lets the cancelled load finish

        requested.IsCancellationRequested.Should().BeTrue();
        _logger.Collector.GetSnapshot().Should().BeEmpty();
    }

    [Fact]
    public void Confirm_SendsTheAutoDispatchChoiceAndTheFocus_AndDoesNotCancel()
    {
        var cut = RenderDialog();
        cut.Find("input[type='checkbox']").Change(true);
        cut.Find("select").Change(nameof(RefactoringScanFocus.Design));

        cut.Find(StartButton).Click();

        _confirmed.Should().Equal((true, RefactoringScanFocus.Design));
        _cancelled.Should().Be(0); // the card keeps its clicks from the overlay, which cancels
    }

    [Fact]
    public void ConfirmClickedTwice_ConfirmsOnce()
    {
        var cut = RenderDialog();

        cut.Find(StartButton).Click();
        cut.Find(StartButton).Click();

        _confirmed.Should().Equal((false, RefactoringScanFocus.All));
    }

    [Theory]
    [InlineData(".modal-card button.btn-cancel")]
    [InlineData(".modal-overlay")]
    public void ClickOnCancelOrOnTheOverlay_Cancels(string selector)
    {
        var cut = RenderDialog();

        cut.Find(selector).Click();

        _cancelled.Should().Be(1);
        _confirmed.Should().BeEmpty();
    }

    [Fact]
    public void ClickOnTheCard_DoesNotReachTheOverlay()
    {
        var cut = RenderDialog();

        var click = () => cut.Find(".modal-card").Click();

        click.Should().Throw<MissingEventHandlerException>();
        _cancelled.Should().Be(0);
    }

    [Theory]
    [InlineData(".modal-overlay")]
    [InlineData("input[type='checkbox']")]
    [InlineData("select")]
    public void Escape_Cancels(string selector)
    {
        var cut = RenderDialog();

        cut.Find(selector).TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Escape" });

        _cancelled.Should().Be(1);
        _confirmed.Should().BeEmpty();
    }

    [Theory]
    [InlineData(".modal-overlay")]
    [InlineData(".modal-card button.btn-cancel")]
    public void Enter_IsLeftToTheFocusedControl(string selector)
    {
        var cut = RenderDialog();

        cut.Find(selector).TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Enter" });

        _cancelled.Should().Be(0);
        _confirmed.Should().BeEmpty();
    }

    [Fact]
    public void TakesTheFocus_OnceWhenItOpens()
    {
        var cut = RenderDialog();

        // The overlay is the element that can take the focus (tabindex); without it Escape needs a click first.
        // Checked before a further render, which drops the reference id from bUnit's markup.
        JSInterop.VerifyFocusAsyncInvoke(calledTimes: 1)[0].Arguments[0].ShouldBeElementReferenceTo(cut.Find(".modal-overlay"));

        cut.Find("input[type='checkbox']").Change(true); // a further render does not take it again

        JSInterop.VerifyFocusAsyncInvoke(calledTimes: 1);
    }

    [Fact]
    public void WhenTheFocusCannotBeSet_TheScanCanStillBeStarted()
    {
        var failure = new JSException("no element");
        JSInterop.SetupVoid(FocusCall, _ => true).SetException(failure);

        var cut = RenderDialog();
        cut.Find(StartButton).Click();

        JSInterop.Invocations[FocusCall].Should().ContainSingle();
        _confirmed.Should().ContainSingle();
        _logger.Collector.GetSnapshot().Should().ContainSingle(r => r.Level == LogLevel.Debug && r.Exception == failure);
    }
}
