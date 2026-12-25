using System.Linq.Expressions;
using System.Net;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Starting a refactoring scan from the repository page (issue #5059).</summary>
public partial class RepositoryPageTests
{
    private const string StartScanButton = ".modal-card button.btn-save";

    private static readonly Expression<Func<IUiConsolidationClient, Task<string>>> AnyScanTrigger = c => c.TriggerAsync(
        It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>());

    /// <summary>The page as a project operator sees it, with the scan dialog open.</summary>
    private IRenderedComponent<RepositoryPage> RenderWithScanDialog(
        Mock<IUiConsolidationClient> consolidation, TimeProvider? time = null)
    {
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.Operator)));
        RegisterServices(SetupConfigClient(MakePage()), SetupSettingsClient(), consolidation, time);
        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));
        OpenScanDialog(cut);
        return cut;
    }

    private static void OpenScanDialog(IRenderedComponent<RepositoryPage> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Contains("Scan for refactorings")).Click();

    /// <summary>A client that answers one scan after the other with the next message.</summary>
    private static Mock<IUiConsolidationClient> ScanAnswers(params string[] messages)
    {
        var consolidation = new Mock<IUiConsolidationClient>();
        var sequence = consolidation.SetupSequence(AnyScanTrigger);
        foreach (var message in messages)
            sequence.ReturnsAsync(message);
        return consolidation;
    }

    private static void VerifyOneScan(Mock<IUiConsolidationClient> consolidation, bool autoDispatch, RefactoringScanFocus focus)
    {
        consolidation.Verify(c => c.TriggerAsync(
            ConsolidationRunType.RefactoringDetection, TestTemplateId, autoDispatch, focus, It.IsAny<CancellationToken>()), Times.Once);
        consolidation.Verify(AnyScanTrigger, Times.Once);
    }

    private static IEnumerable<string> SuccessToasts(IRenderedComponent<RepositoryPage> cut) =>
        cut.FindAll(".agent-toast-stack .settings-status-toast.status-success").Select(e => e.TextContent);

    private static IEnumerable<string> ErrorToasts(IRenderedComponent<RepositoryPage> cut) =>
        cut.FindAll(".agent-toast-stack .settings-status-toast.status-error .toast-message").Select(e => e.TextContent);

    [Fact]
    public void RefactoringScan_Confirm_SendsTheTemplateTheAutoDispatchChoiceAndTheFocus()
    {
        var consolidation = new Mock<IUiConsolidationClient>();
        var cut = RenderWithScanDialog(consolidation);

        cut.Find(".modal-card input[type='checkbox']").Change(true);
        cut.Find("[data-testid='refactoring-focus']").Change(RefactoringScanFocus.Design.ToString());
        cut.Find(StartScanButton).Click();

        VerifyOneScan(consolidation, autoDispatch: true, RefactoringScanFocus.Design);
        cut.FindAll(".modal-overlay").Should().BeEmpty();
    }

    [Fact]
    public void RefactoringScan_ConfirmWithoutChanges_SendsNoAutoDispatchAndAllCategories()
    {
        var consolidation = new Mock<IUiConsolidationClient>();
        var cut = RenderWithScanDialog(consolidation);

        cut.Find(StartScanButton).Click();

        VerifyOneScan(consolidation, autoDispatch: false, RefactoringScanFocus.All);
        cut.FindAll(".settings-status-toast").Should().BeEmpty(); // no answer, no message
    }

    [Fact]
    public void RefactoringScan_Dialog_ShowsTheTemplateAndItsRunParameters()
    {
        var consolidation = new Mock<IUiConsolidationClient>();
        consolidation.Setup(c => c.GetRefactoringScanSettingsAsync(TestTemplateId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiRefactoringScanSettings(7, true, 30, false, false));

        var cut = RenderWithScanDialog(consolidation);

        cut.Find(".modal-description strong").TextContent.Should().Be("DotNet Repo");
        cut.FindAll(".refactoring-modal-param-value").Select(e => e.TextContent).Should().Equal("7", "30 days", "Disabled");
        cut.FindAll(".refactoring-modal-param-override").Should().ContainSingle();
    }

    [Fact]
    public void RefactoringScan_RunParametersRefused_SaysSoAndTheScanStillStarts()
    {
        // Reading the parameters needs a global role; a project operator may start the scan all the same.
        var consolidation = new Mock<IUiConsolidationClient>();
        consolidation.Setup(c => c.GetRefactoringScanSettingsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden));
        var cut = RenderWithScanDialog(consolidation);

        cut.Find(".refactoring-modal-params").TextContent.Trim().Should().Be("The run parameters could not be loaded.");
        cut.FindAll(".refactoring-modal-param-value").Should().BeEmpty();
        cut.Find(StartScanButton).Click();

        VerifyOneScan(consolidation, autoDispatch: false, RefactoringScanFocus.All);
    }

    [Fact]
    public void RefactoringScan_ConfirmedTwice_StartsOneScan()
    {
        var consolidation = new Mock<IUiConsolidationClient>();
        consolidation.Setup(AnyScanTrigger).Returns(new TaskCompletionSource<string>().Task);
        var cut = RenderWithScanDialog(consolidation);
        var start = cut.Find(StartScanButton);

        start.Click();
        var second = () => start.Click(); // the first click closed the dialog

        second.Should().Throw<ElementRemovedFromDomException>();
        consolidation.Verify(AnyScanTrigger, Times.Once);
    }

    [Fact]
    public void RefactoringScan_Queued_ShowsTheApisAnswerAsASuccessToast()
    {
        var cut = RenderWithScanDialog(ScanAnswers("Refactoring Scan queued. It waits: its credential is paused."));

        cut.Find(StartScanButton).Click();

        SuccessToasts(cut).Should().Equal("Refactoring Scan queued. It waits: its credential is paused.");
        ErrorToasts(cut).Should().BeEmpty();
    }

    [Fact]
    public async Task RefactoringScan_Refused_ShowsTheReasonUntilDismissed()
    {
        var consolidation = new Mock<IUiConsolidationClient>();
        consolidation.Setup(AnyScanTrigger).ThrowsAsync(new InvalidOperationException("already running"));
        var time = new FakeTimeProvider();
        var cut = RenderWithScanDialog(consolidation, time);

        cut.Find(StartScanButton).Click();
        time.Advance(TimeSpan.FromMinutes(1));
        await cut.InvokeAsync(() => { });

        ErrorToasts(cut).Should().Equal("already running");
        SuccessToasts(cut).Should().BeEmpty();
    }

    [Fact]
    public void RefactoringScan_RefusedAfterAQueuedOne_RemovesTheEarlierSuccessToast()
    {
        var consolidation = new Mock<IUiConsolidationClient>();
        consolidation.SetupSequence(AnyScanTrigger)
            .ReturnsAsync("Queued.")
            .ThrowsAsync(new InvalidOperationException("already running"));
        var cut = RenderWithScanDialog(consolidation, new FakeTimeProvider());
        cut.Find(StartScanButton).Click();
        SuccessToasts(cut).Should().Equal("Queued.");

        OpenScanDialog(cut);
        cut.Find(StartScanButton).Click();

        SuccessToasts(cut).Should().BeEmpty();
        ErrorToasts(cut).Should().Equal("already running");
    }

    [Fact]
    public async Task RefactoringScan_SuccessToast_FadesAfterFourSeconds()
    {
        var time = new FakeTimeProvider();
        var cut = RenderWithScanDialog(ScanAnswers("Queued."), time);
        cut.Find(StartScanButton).Click();

        time.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromMilliseconds(1));
        await cut.InvokeAsync(() => { });
        SuccessToasts(cut).Should().Equal("Queued.");

        time.Advance(TimeSpan.FromMilliseconds(1));
        cut.WaitForAssertion(() => SuccessToasts(cut).Should().BeEmpty());
    }

    [Fact]
    public async Task RefactoringScan_SuccessToast_TheTimerOfAnEarlierAnswerDoesNotRemoveANewerOne()
    {
        var time = new FakeTimeProvider();
        var cut = RenderWithScanDialog(ScanAnswers("First.", "Second."), time);
        cut.Find(StartScanButton).Click();
        time.Advance(TimeSpan.FromSeconds(3));

        OpenScanDialog(cut);
        cut.Find(StartScanButton).Click();
        time.Advance(TimeSpan.FromSeconds(2)); // past the end of the first answer's timer
        await cut.InvokeAsync(() => { });

        SuccessToasts(cut).Should().Equal("Second.");
        time.Advance(TimeSpan.FromSeconds(2));
        cut.WaitForAssertion(() => SuccessToasts(cut).Should().BeEmpty());
    }

    [Fact]
    public async Task RefactoringScan_PageClosedWhileTheToastShows_EndsItsTimer()
    {
        var time = new RecordingTimeProvider();
        var cut = RenderWithScanDialog(ScanAnswers("Queued."), time);
        cut.Find(StartScanButton).Click();
        var timer = time.Timers.Should().ContainSingle().Which;
        timer.DueTime.Should().Be(TimeSpan.FromSeconds(4));
        timer.Disposed.Should().BeFalse();

        await DisposeComponentsAsync();

        timer.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task RefactoringScan_PageClosedBeforeTheAnswer_StartsNoTimer()
    {
        var answer = new TaskCompletionSource<string>();
        var consolidation = new Mock<IUiConsolidationClient>();
        consolidation.Setup(AnyScanTrigger).Returns(answer.Task);
        var time = new RecordingTimeProvider();
        var cut = RenderWithScanDialog(consolidation, time);
        var confirm = cut.Find(StartScanButton).ClickAsync(new MouseEventArgs());

        await DisposeComponentsAsync();
        answer.SetResult("Queued.");
        await confirm;

        time.Timers.Should().BeEmpty();
    }

    /// <summary>A clock whose timers never fire, which records the timers it is asked for.</summary>
    private sealed class RecordingTimeProvider : TimeProvider
    {
        public List<RecordedTimer> Timers { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new RecordedTimer(dueTime);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class RecordedTimer(TimeSpan due) : ITimer
    {
        public TimeSpan DueTime => due;
        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
