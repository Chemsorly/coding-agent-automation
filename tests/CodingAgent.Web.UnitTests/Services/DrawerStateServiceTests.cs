using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services;

namespace CodingAgent.Web.UnitTests.Services;

public class DrawerStateServiceTests : IDisposable
{
    private readonly DrawerStateService<string> _sut = CreateStringDrawer();

    public void Dispose() { _sut.Dispose(); GC.SuppressFinalize(this); }

    private static PipelineJobTemplate MakeTemplate(string id = "t-1", string name = "Test") =>
        new() { Id = id, Name = name, IssueProviderId = "ip-1", RepoProviderId = "rp-1" };

    private static IssueSummary MakeIssue(string id = "42", string title = "Test Issue") =>
        new() { Identifier = id, Title = title, Labels = Array.Empty<string>() };

    private static PullRequestSummary MakePr() =>
        new() { Identifier = "99", Number = 99, Title = "PR", BranchName = "feat/x", TargetBranch = "main", Url = "http://x", Description = "", Labels = Array.Empty<string>(), IsDraft = false };

    private static DrawerStateService<IssueSummary> CreateIssueDrawer(
        Func<PipelineJobTemplate, Task<string?>>? loadItems = null,
        Func<PipelineJobTemplate, Task<string?>>? loadLabels = null,
        bool closeOnDispatch = false)
    {
        return new DrawerStateService<IssueSummary>(
            loadItems ?? (_ => Task.FromResult<string?>(null)),
            loadLabels ?? (_ => Task.FromResult<string?>(null)),
            (i, t) => Task.FromResult<(bool, string?, string?)>((true, null, "Dispatched")),
            closeOnDispatch);
    }

    private static DrawerStateService<PullRequestSummary> CreatePrDrawer(bool closeOnDispatch = false)
    {
        return new DrawerStateService<PullRequestSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (p, t) => Task.FromResult<(bool, string?, string?)>((true, null, "Dispatched")),
            closeOnDispatch);
    }

    private static DrawerStateService<string> CreateStringDrawer(
        Func<PipelineJobTemplate, Task<string?>>? loadItems = null,
        Func<PipelineJobTemplate, Task<string?>>? loadLabels = null,
        Func<string, PipelineJobTemplate, Task<(bool, string?, string?)>>? dispatch = null,
        bool closeOnDispatch = false)
    {
        return new DrawerStateService<string>(
            loadItems ?? (_ => Task.FromResult<string?>(null)),
            loadLabels ?? (_ => Task.FromResult<string?>(null)),
            dispatch ?? ((_, _) => Task.FromResult<(bool, string?, string?)>((true, null, "dispatched"))),
            closeOnDispatch);
    }

    private static async Task<DrawerStateService<IssueSummary>> CreateAndOpenIssueDrawerAsync(
        bool closeOnDispatch = false)
    {
        var template = MakeTemplate();
        var drawer = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (i, t) => Task.FromResult<(bool, string?, string?)>((true, null, "Dispatched")),
            closeOnDispatch);
        await drawer.OpenAsync(template, null);
        return drawer;
    }

    [Fact]
    public async Task OpenAsync_SetsIsOpen_AndLoadsData()
    {
        var template = MakeTemplate();
        var loadedItems = new List<IssueSummary> { MakeIssue("1"), MakeIssue("2") };
        var loadedLabels = new List<string> { "bug", "enhancement" };

        DrawerStateService<IssueSummary>? captured = null;
        var drawer = new DrawerStateService<IssueSummary>(
            _ =>
            {
                captured!.Items = loadedItems;
                captured.HasMore = true;
                return Task.FromResult<string?>(null);
            },
            _ =>
            {
                captured!.Labels = loadedLabels;
                return Task.FromResult<string?>(null);
            },
            (i, t) => Task.FromResult<(bool, string?, string?)>((true, null, null)));
        captured = drawer;

        var error = await drawer.OpenAsync(template, null);

        Assert.Null(error);
        Assert.True(drawer.IsOpen);
        Assert.Equal(template, drawer.Template);
        Assert.Equal(loadedItems, drawer.Items);
        Assert.True(drawer.HasMore);
        Assert.Equal(loadedLabels, drawer.Labels);
    }

    [Fact]
    public async Task OpenAsync_InvokesNotifyStateChanged()
    {
        var template = MakeTemplate();
        bool notified = false;

        var drawer = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (i, t) => Task.FromResult<(bool, string?, string?)>((true, null, null)));

        var error = await drawer.OpenAsync(template, () => { notified = true; return Task.CompletedTask; });

        Assert.Null(error);
        Assert.True(notified);
        // Verify notifyStateChanged is called AFTER state is set (IsOpen, Template)
        Assert.True(drawer.IsOpen);
        Assert.Equal(template, drawer.Template);
    }

    [Fact]
    public async Task OpenAsync_InvokesPostLoadAsync()
    {
        var template = MakeTemplate();
        var tcs = new TaskCompletionSource<bool>();

        var drawer = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (i, t) => Task.FromResult<(bool, string?, string?)>((true, null, null)),
            postLoadAsync: (_, _) => { tcs.SetResult(true); return Task.CompletedTask; });

        var error = await drawer.OpenAsync(template, null);

        Assert.Null(error);
        // Wait for the fire-and-forget postLoadAsync to complete via TCS signal
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(1000)) == tcs.Task;
        Assert.True(completed, "postLoadAsync should be invoked after successful item load");
    }

    [Fact]
    public async Task Close_ClearsState_AndCancelsCts()
    {
        var drawer = await CreateAndOpenIssueDrawerAsync();

        var token = drawer.CancellationToken;
        Assert.False(token.IsCancellationRequested);

        drawer.Close();

        Assert.False(drawer.IsOpen);
        Assert.Null(drawer.Template);
        Assert.Empty(drawer.Items);
        Assert.Equal(1, drawer.Page);
        Assert.False(drawer.HasMore);
        Assert.Empty(drawer.SelectedLabels);
        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public async Task SwitchAsync_ReusesCache_WhenHasData()
    {
        var template = MakeTemplate();
        var drawer = await CreateAndOpenIssueDrawerAsync();
        drawer.Template = template;
        drawer.Items = new List<IssueSummary> { MakeIssue() };

        // Simulate hidden (IsOpen=false) but data still cached
        drawer.IsOpen = false;

        var error = await drawer.SwitchAsync(
            "t-1", null,
            (id, ns) => Task.FromResult<PipelineJobTemplate?>(template));

        Assert.Null(error);
        Assert.True(drawer.IsOpen);
        Assert.Equal(template, drawer.Template);
    }

    [Fact]
    public async Task SwitchAsync_FallsThroughToOpen_WhenNoData()
    {
        bool openCalled = false;
        var template = MakeTemplate();
        var drawer = new DrawerStateService<IssueSummary>(
            _ => { openCalled = true; return Task.FromResult<string?>(null); },
            _ => Task.FromResult<string?>(null),
            (i, t) => Task.FromResult<(bool, string?, string?)>((true, null, null)));

        drawer.IsOpen = false;
        drawer.Template = null;
        drawer.Items.Clear();

        var error = await drawer.SwitchAsync(
            "t-1", null,
            (id, ns) => Task.FromResult<PipelineJobTemplate?>(template));

        Assert.Null(error);
        Assert.True(openCalled, "SwitchAsync should call OpenAsync on cache miss");
        Assert.True(drawer.IsOpen);
        Assert.Equal(template, drawer.Template);
    }

    [Fact]
    public async Task DispatchAsync_ClosesOnSuccess_WhenCloseOnDispatchSet()
    {
        bool dispatchCalled = false;
        var drawer = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (i, t) => { dispatchCalled = true; return Task.FromResult<(bool, string?, string?)>((true, null, "ok")); },
            closeOnDispatch: true);

        drawer.Template = MakeTemplate();
        drawer.IsOpen = true;

        var (success, error, msg) = await drawer.DispatchAsync(MakeIssue(), null);

        Assert.True(success);
        Assert.Equal("ok", msg);
        Assert.True(dispatchCalled);
        Assert.False(drawer.IsOpen);
    }

    [Fact]
    public async Task DispatchAsync_StaysOpenOnSuccess_WhenCloseOnDispatchFalse()
    {
        var drawer = CreatePrDrawer(closeOnDispatch: false);
        drawer.Template = MakeTemplate();
        drawer.IsOpen = true;

        var (success, _, _) = await drawer.DispatchAsync(MakePr(), null);

        Assert.True(success);
        Assert.True(drawer.IsOpen); // stays open
    }

    [Fact]
    public async Task DispatchAsync_ReturnsError_WhenTemplateIsNull()
    {
        var drawer = CreateIssueDrawer(closeOnDispatch: true);

        var (success, error, msg) = await drawer.DispatchAsync(MakeIssue(), null);

        Assert.False(success);
        Assert.Contains("template", error, StringComparison.OrdinalIgnoreCase);
        Assert.False(drawer.IsDispatching); // flag reset
    }

    [Fact]
    public async Task DispatchAsync_SetsAndResetsDispatchingFlag()
    {
        var drawer = CreateIssueDrawer(closeOnDispatch: true);
        drawer.Template = MakeTemplate();

        await drawer.DispatchAsync(MakeIssue(), null);

        Assert.False(drawer.IsDispatching);
    }

    [Fact]
    public async Task DispatchAsync_InvokesNotifyStateChanged_OnSuccessWhenCloseOnDispatch()
    {
        bool notified = false;
        var drawer = CreateIssueDrawer(closeOnDispatch: true);
        drawer.Template = MakeTemplate();
        drawer.IsOpen = true;

        await drawer.DispatchAsync(MakeIssue(), () => { notified = true; return Task.CompletedTask; });

        Assert.True(notified);
    }

    [Fact]
    public async Task DispatchAsync_DoesNotClose_OnFailure()
    {
        var drawer = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (i, t) => Task.FromResult<(bool, string?, string?)>((false, "dispatch failed", null)),
            closeOnDispatch: true);

        drawer.Template = MakeTemplate();
        drawer.IsOpen = true;

        var (success, error, _) = await drawer.DispatchAsync(MakeIssue(), null);

        Assert.False(success);
        Assert.Equal("dispatch failed", error);
        Assert.True(drawer.IsOpen, "Drawer should stay open on failed dispatch even with closeOnDispatch");
    }

    [Fact]
    public async Task CancellationToken_IsValid_WhenDrawerOpen()
    {
        var drawer = await CreateAndOpenIssueDrawerAsync();

        var token = drawer.CancellationToken;
        Assert.NotEqual(CancellationToken.None, token);
        Assert.False(token.IsCancellationRequested);
    }

    [Fact]
    public async Task CancellationToken_IsCancelled_AfterDrawerClose()
    {
        var drawer = await CreateAndOpenIssueDrawerAsync();

        var token = drawer.CancellationToken;
        drawer.Close();

        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public async Task CancellationToken_PerDrawerIsolation()
    {
        var drawer1 = await CreateAndOpenIssueDrawerAsync();
        var drawer2 = await CreateAndOpenIssueDrawerAsync();

        var token1 = drawer1.CancellationToken;
        var token2 = drawer2.CancellationToken;

        Assert.NotEqual(CancellationToken.None, token1);
        Assert.NotEqual(CancellationToken.None, token2);

        drawer1.Close();
        Assert.True(token1.IsCancellationRequested);
        Assert.False(token2.IsCancellationRequested);
    }

    [Fact]
    public void ToggleLabel_AddsOnFirstCall_RemovesOnSecondCall()
    {
        var drawer = CreateIssueDrawer();

        drawer.ToggleLabel("bug");

        Assert.Contains("bug", drawer.SelectedLabels);

        drawer.ToggleLabel("bug");

        Assert.DoesNotContain("bug", drawer.SelectedLabels);
    }

    [Fact]
    public void ClearLabelFilter_ClearsSelectedLabels()
    {
        var drawer = CreateIssueDrawer();
        drawer.ToggleLabel("bug");
        drawer.ToggleLabel("enhancement");

        drawer.ClearLabelFilter();

        Assert.Empty(drawer.SelectedLabels);
    }

    [Fact]
    public void ClearItems_ResetsAllState()
    {
        var drawer = CreateIssueDrawer();
        drawer.Items = new List<IssueSummary> { MakeIssue() };
        drawer.Page = 5;
        drawer.HasMore = true;
        drawer.ToggleLabel("bug");

        drawer.ClearItems();

        Assert.Empty(drawer.Items);
        Assert.Equal(1, drawer.Page);
        Assert.False(drawer.HasMore);
        Assert.Empty(drawer.SelectedLabels);
    }

    [Fact]
    public async Task Dispose_CancelsCts()
    {
        var drawer = await CreateAndOpenIssueDrawerAsync();

        var token = drawer.CancellationToken;
        drawer.Dispose();

        Assert.True(token.IsCancellationRequested);

        // double-dispose safe
        drawer.Dispose();
    }

    [Fact]
    public async Task OpenAsync_IsLoadingWhenTheDrawerIsFirstShown()
    {
        bool? loadingWhenShown = null;

        // The loaders of _sut never write Loading, so only OpenAsync sets and resets it here.
        await _sut.OpenAsync(MakeTemplate(), () => { loadingWhenShown = _sut.Loading; return Task.CompletedTask; });

        loadingWhenShown.Should().BeTrue();
        _sut.Loading.Should().BeFalse();
    }

    [Fact]
    public async Task OpenAsync_ReturnsError_WhenLoadItemsFails()
    {
        var template = MakeTemplate();
        bool postLoadCalled = false;

        var drawer = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>("Failed to load items"),
            _ => Task.FromResult<string?>(null),
            (i, t) => Task.FromResult<(bool, string?, string?)>((true, null, null)),
            postLoadAsync: (_, _) => { postLoadCalled = true; return Task.CompletedTask; });

        var error = await drawer.OpenAsync(template, null);

        Assert.Equal("Failed to load items", error);
        // postLoadAsync is never started when loadItems returns an error — OpenAsync returns
        // before reaching the fire-and-forget line, so no delay is needed to check this.
        Assert.False(postLoadCalled, "postLoadAsync should not be invoked when items fail to load");
    }

    [Fact]
    public async Task SwitchAsync_ReturnsNull_WhenResolveTemplateReturnsNull()
    {
        var drawer = CreateIssueDrawer();
        drawer.IsOpen = false;
        drawer.Items.Clear();

        var error = await drawer.SwitchAsync(
            "nonexistent", null,
            (id, ns) => Task.FromResult<PipelineJobTemplate?>(null));

        Assert.Null(error);
        Assert.False(drawer.IsOpen);
    }

    // ── Initial state ─────────────────────────────────────────────────────

    [Fact]
    public void InitialState_IsClosedAndEmpty()
    {
        _sut.IsOpen.Should().BeFalse();
        _sut.Template.Should().BeNull();
        _sut.Items.Should().BeEmpty();
        _sut.Labels.Should().BeEmpty();
        _sut.IsDispatching.Should().BeFalse();
        _sut.Page.Should().Be(1);
        _sut.HasMore.Should().BeFalse();
    }

    [Fact]
    public void InitialState_CancellationToken_IsValid()
    {
        // CTS pre-created at construction — token must be usable before first open
        _sut.CancellationToken.Should().NotBe(CancellationToken.None);
    }

    // ── Open ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task OpenAsync_ResetsCancellationToken()
    {
        var tokenBefore = _sut.CancellationToken;
        await _sut.OpenAsync(MakeTemplate(), null);
        var tokenAfter = _sut.CancellationToken;

        // A new CTS was created — the token itself is different
        tokenBefore.Should().NotBe(tokenAfter);
    }

    // ── Template change ───────────────────────────────────────────────────

    /// <summary>A drawer that lists one item named after the loaded template and records each load.</summary>
    private static DrawerStateService<string> CreateListingDrawer(List<string> loaded)
    {
        DrawerStateService<string>? drawer = null;
        drawer = CreateStringDrawer(loadItems: template =>
        {
            loaded.Add(template.Id);
            drawer!.Items = [$"{template.Id}-item"];
            return Task.FromResult<string?>(null);
        });
        return drawer;
    }

    [Theory]
    [InlineData("t-2", true, 1, 0)] // another template's items
    [InlineData("t-1", false, 1, 1)] // the same template without items
    [InlineData("t-1", true, 0, 1)] // the same template's items: reused
    public async Task SwitchAsync_ReusesTheItems_OnlyWhenTheyAreThisTemplates(
        string switchTo, bool hasItems, int expectedLoads, int expectedSelectedLabels)
    {
        var loaded = new List<string>();
        var resolved = new List<string>();
        using var drawer = CreateListingDrawer(loaded);
        await drawer.OpenAsync(MakeTemplate("t-1"), null);
        if (!hasItems) drawer.Items.Clear();
        drawer.ToggleLabel("bug");
        drawer.IsOpen = false;
        loaded.Clear();

        await drawer.SwitchAsync(switchTo, null, (id, _) =>
        {
            resolved.Add(id);
            return Task.FromResult<PipelineJobTemplate?>(MakeTemplate(id));
        });

        loaded.Should().HaveCount(expectedLoads);
        resolved.Should().HaveCount(expectedLoads);
        drawer.IsOpen.Should().BeTrue();
        drawer.Items.Should().Equal($"{switchTo}-item");
        drawer.SelectedLabels.Should().HaveCount(expectedSelectedLabels);
    }

    [Fact]
    public async Task OpenAsync_ForAnotherTemplate_DropsTheFirstOnesStateBeforeTheDrawerIsShown()
    {
        await _sut.OpenAsync(MakeTemplate("t-1"), null);
        _sut.Items.Add("item-1");
        _sut.Labels = ["bug"];
        _sut.ToggleLabel("bug");
        _sut.Page = 3;
        _sut.HasMore = true;
        var whenShown = (Items: -1, Labels: -1, SelectedLabels: -1, Page: -1, HasMore: true);

        await _sut.OpenAsync(MakeTemplate("t-2"), () =>
        {
            whenShown = (_sut.Items.Count, _sut.Labels.Count, _sut.SelectedLabels.Count, _sut.Page, _sut.HasMore);
            return Task.CompletedTask;
        });

        whenShown.Should().Be((0, 0, 0, 1, false));
    }

    [Fact]
    public async Task OpenAsync_KeepsTheLabelFilter_WhenTheSameTemplateWasRenamed()
    {
        await _sut.OpenAsync(MakeTemplate(name: "Before"), null);
        _sut.ToggleLabel("bug");

        await _sut.OpenAsync(MakeTemplate(name: "After"), null);

        _sut.SelectedLabels.Should().Equal("bug");
    }

    [Fact]
    public async Task OpenAsync_ReportsATemplateChange_OnlyWhenTheTemplateIdDiffers()
    {
        var changes = 0;
        using var drawer = new DrawerStateService<string>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult<(bool, string?, string?)>((true, null, null)),
            onTemplateChanged: () => changes++);

        await drawer.OpenAsync(MakeTemplate("t-1"), null);
        changes.Should().Be(1, "no template was open before");
        await drawer.OpenAsync(MakeTemplate("t-1"), null);
        changes.Should().Be(1);
        await drawer.OpenAsync(MakeTemplate("t-2"), null);
        changes.Should().Be(2);
        drawer.Close();
        await drawer.OpenAsync(MakeTemplate("t-2"), null);
        changes.Should().Be(3, "Close forgets the template");
    }

    // ── Slow loads ────────────────────────────────────────────────────────

    /// <summary>A drawer whose load of t-1 waits for <paramref name="firstLoad"/> and that records its post-load actions.</summary>
    private static DrawerStateService<string> CreateDrawerWithSlowFirstLoad(Task<string?> firstLoad, List<string> postLoaded) =>
        new(
            template => template.Id == "t-1" ? firstLoad : Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult<(bool, string?, string?)>((true, null, null)),
            postLoadAsync: (template, _) => { postLoaded.Add(template.Id); return Task.CompletedTask; });

    [Fact]
    public async Task OpenAsync_RunsNoPostLoadAction_ForAnOpenThatAnotherOpenReplaced()
    {
        var firstLoad = new TaskCompletionSource<string?>();
        var postLoaded = new List<string>();
        using var drawer = CreateDrawerWithSlowFirstLoad(firstLoad.Task, postLoaded);
        var firstOpen = drawer.OpenAsync(MakeTemplate("t-1"), null);

        await drawer.OpenAsync(MakeTemplate("t-2"), null);
        firstOpen.IsCompleted.Should().BeFalse();
        firstLoad.SetResult(null);
        await firstOpen;

        postLoaded.Should().Equal("t-2");
    }

    [Fact]
    public async Task OpenAsync_RunsNoPostLoadAction_WhenTheDrawerWasClosedDuringTheLoad()
    {
        var firstLoad = new TaskCompletionSource<string?>();
        var postLoaded = new List<string>();
        using var drawer = CreateDrawerWithSlowFirstLoad(firstLoad.Task, postLoaded);
        var firstOpen = drawer.OpenAsync(MakeTemplate("t-1"), null);

        drawer.Close();
        firstOpen.IsCompleted.Should().BeFalse();
        firstLoad.SetResult(null);
        await firstOpen;

        postLoaded.Should().BeEmpty();
    }

    [Fact]
    public async Task OpenAsync_CancelsThePostLoadToken_WhenAnotherTemplateIsOpenedOrTheDrawerIsClosed()
    {
        var tokens = new List<CancellationToken>();
        using var drawer = new DrawerStateService<string>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult<(bool, string?, string?)>((true, null, null)),
            postLoadAsync: (_, token) => { tokens.Add(token); return Task.CompletedTask; });

        await drawer.OpenAsync(MakeTemplate("t-1"), null);
        tokens.Should().ContainSingle().Which.IsCancellationRequested.Should().BeFalse();

        await drawer.OpenAsync(MakeTemplate("t-2"), null);
        tokens.Select(t => t.IsCancellationRequested).Should().Equal(true, false);

        drawer.Close();
        tokens.Select(t => t.IsCancellationRequested).Should().Equal(true, true);
    }

    // ── Close ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Close_ClearsItems()
    {
        await _sut.OpenAsync(MakeTemplate(), null);
        _sut.Items.Add("item-1");
        _sut.Close();

        _sut.Items.Should().BeEmpty();
        _sut.Page.Should().Be(1);
    }

    [Fact]
    public async Task Close_ClearsSelectedLabels()
    {
        await _sut.OpenAsync(MakeTemplate(), null);
        _sut.ToggleLabel("kiro");
        _sut.Close();

        _sut.SelectedLabels.Should().BeEmpty();
    }

    // ── Dispatch ──────────────────────────────────────────────────────────

    [Fact]
    public async Task DispatchAsync_IsDispatchingFalseEvenOnException()
    {
        using var sut = CreateStringDrawer(dispatch: (_, _) => throw new InvalidOperationException("dispatch failed"));
        await sut.OpenAsync(MakeTemplate(), null);

        var act = () => sut.DispatchAsync("item", null);
        await act.Should().ThrowAsync<InvalidOperationException>();
        sut.IsDispatching.Should().BeFalse();
    }

    // ── Label management ──────────────────────────────────────────────────

    [Fact]
    public void ToggleLabel_MultipleLabels()
    {
        _sut.ToggleLabel("kiro");
        _sut.ToggleLabel("dotnet");
        _sut.SelectedLabels.Should().HaveCount(2);
    }
}
