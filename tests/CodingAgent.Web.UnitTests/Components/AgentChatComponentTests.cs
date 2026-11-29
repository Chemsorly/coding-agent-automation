using CodingAgent.Web.Auth;
using AwesomeAssertions;
using CodingAgent.Web.UnitTests.Auth;
using Bunit;
using Moq;
using CodingAgent.Api.Client;
using CodingAgent.Contracts.Ui;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The AgentChat page's services. Since spec 051 2.5b the page reaches the API only through
/// <see cref="IUiChatClient"/> (launch, prompt, keepalive, end) and <see cref="IUiConfigClient"/> (projects);
/// the API resolves profiles and builds prompts (ChatServiceTests). The hub mock starts disconnected and
/// connects on <c>StartAsync</c>. Each derived class sets the user's access.
/// </summary>
public abstract class AgentChatTestBase : BunitContext
{
    protected const string ProfileId = "chat-profile";
    protected const string FakeAgentId = "chat-agent-1";

    protected Mock<IUiChatClient> Chat { get; } = new();
    protected Mock<IUiConfigClient> Config { get; } = new();
    protected Mock<IUiHubConnection> Hub { get; } = new();

    protected AgentChatTestBase()
    {
        Chat.Setup(c => c.GetOptionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatOptions([new UiChatProfile(ProfileId, "Chat profile", JobTemplateProviderType.Kiro, ["auto"], ["auto"], "auto", "auto")], 120));
        Chat.Setup(c => c.StartAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatSession(FakeAgentId, "auto"));
        Config.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<UiProject>());

        var connected = false;
        Hub.Setup(h => h.State).Returns(() => connected ? HubConnectionState.Connected : HubConnectionState.Disconnected);
        Hub.Setup(h => h.StartAsync(It.IsAny<CancellationToken>())).Callback(() => connected = true).Returns(Task.CompletedTask);
        Hub.Setup(h => h.InvokeAsync(It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Hub.Setup(h => h.On<string, IReadOnlyList<string>>(It.IsAny<string>(), It.IsAny<Action<string, IReadOnlyList<string>>>())).Returns(Mock.Of<IDisposable>());
        Hub.Setup(h => h.On<string, int, string?>(It.IsAny<string>(), It.IsAny<Action<string, int, string?>>())).Returns(Mock.Of<IDisposable>());

        Services.AddSingleton(Chat.Object);
        Services.AddSingleton(Config.Object);
        Services.AddSingleton(Hub.Object);
        Services.AddSingleton(new Mock<IJSRuntime>().Object);
    }

    protected async Task<IRenderedComponent<AgentChat>> RenderAndClickLaunchAsync()
    {
        var cut = Render<AgentChat>();
        await cut.InvokeAsync(() => cut.Find("select#profile-select").Change(ProfileId));
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("Launch Chat Pod")).Click());
        return cut;
    }

    protected async Task<IRenderedComponent<AgentChat>> LaunchAsync()
    {
        var cut = await RenderAndClickLaunchAsync();
        cut.WaitForAssertion(() => Assert.Contains("chat-window", cut.Markup), timeout: TimeSpan.FromSeconds(5));
        return cut;
    }

    protected static async Task SendPromptAsync(IRenderedComponent<AgentChat> cut, string text = "hello")
    {
        await cut.InvokeAsync(() => cut.Find("textarea.chat-input").Input(text));
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Trim() == "Send").Click());
    }

    protected int SubscribeCount() => Hub.Invocations
        .Count(i => i.Method.Name == nameof(IUiHubConnection.InvokeAsync)
                    && i.Arguments[0] is string m && m == HubMethodNames.SubscribeToChat
                    && i.Arguments[1] is string agent && agent == FakeAgentId);
}

/// <summary>bUnit component tests for the AgentChat page: setup UI, launch, prompt and end.</summary>
public class AgentChatComponentTests : AgentChatTestBase
{
    public AgentChatComponentTests()
    {
        Services.AddTestAccess(); // Spec 049: global admin, so every control renders as before
    }

    [Fact]
    public void AgentChat_RendersPageHeader()
    {
        var cut = Render<AgentChat>();

        Assert.Contains("Agent Chat", cut.Markup);
        Assert.NotNull(cut.Find("h1"));
    }

    [Fact]
    public void AgentChat_ShowsChatSetupSection()
    {
        var cut = Render<AgentChat>();

        Assert.Contains("Interactive Chat", cut.Markup);
        Assert.Contains("Select an agent profile to launch a dedicated chat pod", cut.Markup);
        Assert.Contains("Launch Chat Pod", cut.Markup);
        Assert.NotNull(cut.Find("select#profile-select"));
    }

    [Fact]
    public void AgentChat_LaunchButton_DisabledWhenNoProfileSelected()
    {
        var cut = Render<AgentChat>();

        var launchBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Launch Chat Pod"));
        Assert.True(launchBtn.HasAttribute("disabled"));
    }

    [Fact]
    public void AgentChat_OffersTheProfilesTheApiReturns_WithTheirTool()
    {
        Chat.Setup(c => c.GetOptionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new UiChatOptions(
        [
            new UiChatProfile("claude", "Claude", JobTemplateProviderType.Claude, ["auto"], ["auto"], "auto", "auto"),
            new UiChatProfile("kiro", "Kiro", JobTemplateProviderType.Kiro, ["auto"], ["auto"], "auto", "auto"),
        ], 120));

        var cut = Render<AgentChat>();

        cut.FindAll("#profile-select option").Select(o => o.GetAttribute("value")).Should().Equal("", "claude", "kiro");
        cut.Find("#profile-select option[value='claude']").TextContent.Should().Be("Claude (Claude Code)");
        cut.Markup.Should().NotContain("No enabled agent profile runs on a job template with a tool");
    }

    // Spec 056 req 4.5: a paused profile stays offered and says why a launch would be refused.
    [Fact]
    public async Task AgentChat_APausedProfile_ShowsThePauseText()
    {
        const string text = "Kiro paused — quota used up, since 2026-11-02 05:00 UTC";
        Chat.Setup(c => c.GetOptionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatOptions([new UiChatProfile(ProfileId, "Chat profile", JobTemplateProviderType.Kiro, ["auto"], ["auto"], "auto", "auto", text)], 120));

        var cut = Render<AgentChat>();
        await cut.InvokeAsync(() => cut.Find("select#profile-select").Change(ProfileId));

        cut.Find("[data-testid='chat-profile-paused']").TextContent.Should().Contain(text);
        cut.FindAll("#profile-select option").Select(o => o.GetAttribute("value")).Should().Contain(ProfileId);
    }

    [Fact]
    public void AgentChat_ShowsHint_WhenNoProfileCanBeLaunched()
    {
        Chat.Setup(c => c.GetOptionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new UiChatOptions([], 120));

        var cut = Render<AgentChat>();

        cut.Markup.Should().Contain("No agent profile runs on a job template with a tool");
        cut.FindAll("#profile-select option").Should().ContainSingle();
    }

    [Fact]
    public void AgentChat_WhenTheApiCannotBeReached_StillRendersAndSaysSo()
    {
        Chat.Setup(c => c.GetOptionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("connection refused"));

        var cut = Render<AgentChat>();

        cut.Find(".agent-detail-warning").TextContent.Should().Contain("Could not load the agent profiles and projects. Reload the page.");
        cut.FindAll("#profile-select option").Should().ContainSingle();
    }

    [Fact]
    public void AgentChat_DoesNotShowChatWindow_Initially()
    {
        var cut = Render<AgentChat>();

        Assert.DoesNotContain("chat-window", cut.Markup);
        Assert.DoesNotContain("End Chat", cut.Markup);
    }

    [Fact]
    public void AgentChat_DisposesWithoutError()
    {
        var cut = Render<AgentChat>();
        var markupBeforeDispose = cut.Markup;
        cut.Dispose();
        Assert.True(cut.IsDisposed);
        Assert.Contains("Agent Chat", markupBeforeDispose);
    }

    [Fact]
    public async Task Launch_StartsTheChatForTheProfile_AndShowsItsModel()
    {
        // Regression: the header showed "model: auto" when the profile's model was lost on the way.
        Chat.Setup(c => c.StartAsync(ProfileId, null, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatSession(FakeAgentId, "claude-opus-5-5"));

        var cut = await LaunchAsync();

        cut.Find(".chat-agent-info").TextContent.Should().Contain(FakeAgentId).And.Contain("Chat profile · claude-opus-5-5");
    }

    [Fact]
    public async Task Launch_JoinsTheChatsHubGroupOnce_AndEachPromptGetsItsOwnSession()
    {
        var cut = await LaunchAsync();
        cut.WaitForAssertion(() => SubscribeCount().Should().Be(1), timeout: TimeSpan.FromSeconds(5));

        await SendPromptAsync(cut, "hello there");

        cut.WaitForAssertion(() => Chat.Verify(c => c.SendPromptAsync(FakeAgentId, It.IsAny<string>(), "hello there", It.IsAny<CancellationToken>()), Times.Once));
        SubscribeCount().Should().Be(1, "replies carry their session ID, so one subscription serves every prompt");
    }

    [Fact]
    public async Task Prompt_ThatIsRefused_ShowsTheReason()
    {
        Chat.Setup(c => c.SendPromptAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The chat pod is disconnected."));
        var cut = await LaunchAsync();

        await SendPromptAsync(cut);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("❌ Failed to send prompt: The chat pod is disconnected."));
    }

    [Fact]
    public async Task EndChat_EndsTheChatInTheApi()
    {
        var cut = await LaunchAsync();

        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("End Chat")).Click());

        cut.WaitForAssertion(() => Chat.Verify(c => c.TerminateAsync(FakeAgentId, It.IsAny<CancellationToken>()), Times.Once));
        cut.Markup.Should().NotContain("chat-window");
    }
}

/// <summary>
/// The hub connection is NOT started during page initialization (prerender), only after the user
/// launches a chat pod. Starting SignalR in OnInitializedAsync fails with 404 because prerender runs
/// before the interactive circuit exists.
/// </summary>
public class AgentChatHubStartTimingTests : AgentChatTestBase
{
    public AgentChatHubStartTimingTests()
    {
        Services.AddTestAccess();
    }

    [Fact]
    public void AgentChat_DoesNotStartHubDuringPageInitialization()
    {
        Render<AgentChat>();

        // The positive counterparts below keep this negative check meaningful.
        Hub.Verify(h => h.StartAsync(It.IsAny<CancellationToken>()), Times.Never,
            "Hub StartAsync must not be called during page initialization (prerender runs before the interactive circuit exists, causing 404)");
    }

    [Fact]
    public void AgentChat_DoesNotRegisterHubHandlersDuringPageInitialization()
    {
        Render<AgentChat>();

        Hub.Verify(h => h.On<string, IReadOnlyList<string>>(It.IsAny<string>(), It.IsAny<Action<string, IReadOnlyList<string>>>()), Times.Never);
        Hub.Verify(h => h.On<string, int, string?>(It.IsAny<string>(), It.IsAny<Action<string, int, string?>>()), Times.Never);
    }

    [Fact]
    public async Task AgentChat_StartsHubAfterLaunchChatPod()
    {
        await LaunchAsync();

        Hub.Verify(h => h.StartAsync(It.IsAny<CancellationToken>()), Times.Once,
            "Hub StartAsync must be called exactly once after LaunchChatPod succeeds");
    }

    [Fact]
    public async Task AgentChat_RegistersHubHandlersAfterLaunchChatPod()
    {
        await LaunchAsync();

        Hub.Verify(h => h.On<string, IReadOnlyList<string>>(HubMethodNames.OnChatResponse, It.IsAny<Action<string, IReadOnlyList<string>>>()), Times.Once);
        Hub.Verify(h => h.On<string, int, string?>(HubMethodNames.OnChatCompleted, It.IsAny<Action<string, int, string?>>()), Times.Once);
    }
}

/// <summary>Spec 049 (D13): Agent Chat is project-scoped.</summary>
public class AgentChatAccessTests : AgentChatTestBase
{
    public AgentChatAccessTests()
    {
        Config.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<UiProject>
        {
            new("6f1c2a9e-0000-0000-0000-00000000000a", "payments", true),
            new("6f1c2a9e-0000-0000-0000-00000000000b", "billing", true),
        });
    }

    private static string[] ProjectOptions(IRenderedComponent<AgentChat> cut) =>
        cut.FindAll("#project-select-k8s option").Select(o => o.GetAttribute("value") ?? "").ToArray();

    [Fact]
    public void ScopedOperator_ChoosesOnlyFromOperableProjects_AndMustChooseOne()
    {
        Services.AddTestAccess(TestAccess.Scoped(("6f1c2a9e-0000-0000-0000-00000000000a", AccessRole.Operator), ("6f1c2a9e-0000-0000-0000-00000000000b", AccessRole.ReadOnly)));

        var cut = Render<AgentChat>();

        ProjectOptions(cut).Should().Equal("6f1c2a9e-0000-0000-0000-00000000000a");
    }

    [Fact]
    public async Task ScopedOperator_LaunchesInTheirProject()
    {
        Services.AddTestAccess(TestAccess.Scoped(("6f1c2a9e-0000-0000-0000-00000000000a", AccessRole.Operator)));

        await LaunchAsync();

        Chat.Verify(c => c.StartAsync(ProfileId, "6f1c2a9e-0000-0000-0000-00000000000a", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void GlobalOperator_MayChatWithoutAProject()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Operator));

        var cut = Render<AgentChat>();

        ProjectOptions(cut).Should().Equal("", "6f1c2a9e-0000-0000-0000-00000000000b", "6f1c2a9e-0000-0000-0000-00000000000a");
    }
}

/// <summary>A launch the API refuses, or a pod it cannot start, shows the API's reason (ChatServiceTests word them).</summary>
public class AgentChatLaunchErrorTests : AgentChatTestBase
{
    public AgentChatLaunchErrorTests()
    {
        Services.AddTestAccess();
    }

    [Fact]
    public async Task LaunchChatPod_Refused_ShowsTheApisReason()
    {
        Chat.Setup(c => c.StartAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Pod did not connect within 120s. Check cluster logs."));

        var cut = await RenderAndClickLaunchAsync();

        cut.WaitForAssertion(() =>
            cut.Find(".agent-detail-warning").TextContent.Trim().Should().Contain("Pod did not connect within 120s. Check cluster logs."));
        cut.Markup.Should().NotContain("chat-window");
    }

    [Fact]
    public async Task LaunchChatPod_UnexpectedError_ShowsLaunchFailed()
    {
        Chat.Setup(c => c.StartAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Service Unavailable"));

        var cut = await RenderAndClickLaunchAsync();

        cut.WaitForAssertion(() =>
            cut.Find(".agent-detail-warning").TextContent.Trim().Should().Contain("Launch failed: Service Unavailable"));
    }
}

/// <summary>
/// AgentChat joins its chat pod's group on the UI hub again after a reconnect, and the reconnect handler is
/// removed when the chat ends or the component is disposed. Issue #3551: hub group membership is lost on
/// reconnect, so in-flight responses only keep arriving if SubscribeToChat runs again.
/// </summary>
public class AgentChatReconnectTests : AgentChatTestBase
{
    public AgentChatReconnectTests()
    {
        Services.AddTestAccess();
    }

    private async Task<IRenderedComponent<AgentChat>> LaunchAndWaitForSubscribeAsync()
    {
        var cut = await LaunchAsync();
        cut.WaitForAssertion(() => SubscribeCount().Should().Be(1), timeout: TimeSpan.FromSeconds(5));
        return cut;
    }

    [Fact]
    public async Task AgentChat_JoinsTheChatGroupAgain_AfterReconnect()
    {
        var cut = await LaunchAndWaitForSubscribeAsync();

        Hub.Raise(m => m.Reconnected += null, "conn-2");

        cut.WaitForAssertion(() => SubscribeCount().Should().Be(2), timeout: TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AgentChat_DoesNotSubscribeOnReconnect_BeforeAChatIsLaunched()
    {
        Render<AgentChat>();

        Hub.Raise(m => m.Reconnected += null, "conn-2");
        await Task.Delay(200);

        SubscribeCount().Should().Be(0, "no chat pod is running yet");
    }

    [Fact]
    public async Task AgentChat_LeavesTheChatGroup_AndDoesNotSubscribeOnReconnect_AfterChatEnds()
    {
        var cut = await LaunchAndWaitForSubscribeAsync();
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("End Chat")).Click());
        cut.WaitForAssertion(() => Assert.DoesNotContain("chat-window", cut.Markup), timeout: TimeSpan.FromSeconds(5));

        Hub.Raise(m => m.Reconnected += null, "conn-2");
        await Task.Delay(200);

        SubscribeCount().Should().Be(1);
        Hub.Verify(h => h.InvokeAsync(HubMethodNames.UnsubscribeFromChat, FakeAgentId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AgentChat_RemovesReconnectedHandlerOnDispose()
    {
        var cut = await LaunchAndWaitForSubscribeAsync();

        await cut.Instance.DisposeAsync();
        Hub.Raise(m => m.Reconnected += null, "conn-2");
        await Task.Delay(200);

        SubscribeCount().Should().Be(1);
    }
}

/// <summary>
/// Two profiles backed by the same job template are both offered and each launches with its own model.
/// Acceptance criterion: "Two profiles that share one job template can both be chatted with, each with
/// its own model and MCP servers. The component test passes."
/// </summary>
// TODO: Issue #3561 §7 requires two additional new component tests that are not present here because the
// behaviors they cover are implemented server-side in ChatService and are not observable from a bUnit
// component test:
//   (a) "Only enabled profiles with an existing template are offered" — the filtering of disabled profiles
//       and profiles whose JobTemplateKey() has no matching template happens in ChatService.GetOptionsAsync,
//       not in the component. Coverage belongs in a ChatService or API integration test.
//   (b) "The first chat prompt carries the selected profile's MCP servers, merged with the project's" —
//       the component posts only UiChatPromptRequest(SessionId, Text); MCP-server merging is performed
//       server-side. Coverage belongs in a ChatService or API integration test.
public class AgentChatTwoProfileSameTemplateTests : AgentChatTestBase
{
    private const string ProfileA = "profile-a";
    private const string ProfileB = "profile-b";

    public AgentChatTwoProfileSameTemplateTests()
    {
        Services.AddTestAccess();
        Chat.Setup(c => c.GetOptionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatOptions([
                new UiChatProfile(ProfileA, "Profile A", JobTemplateProviderType.Kiro, ["auto"], ["auto"], "auto", "auto"),
                new UiChatProfile(ProfileB, "Profile B", JobTemplateProviderType.Kiro, ["auto"], ["auto"], "auto", "auto"),
            ], 120));
        Chat.Setup(c => c.StartAsync(ProfileA, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatSession("agent-a", "gpt-4o"));
        Chat.Setup(c => c.StartAsync(ProfileB, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatSession("agent-b", "claude-sonnet-4-5"));
    }

    [Fact]
    public void BothProfiles_AreOfferedInTheSelect()
    {
        var cut = Render<AgentChat>();

        // TODO: [WARNING] Profiles are seeded in alphabetical order ("Profile A", "Profile B"), so this
        // ordering assertion passes whether or not the component actually sorts by DisplayName. To properly
        // cover sort-by-DisplayName, seed profiles out of alphabetical order (e.g. "Profile B" before
        // "Profile A") and assert that "Profile A" appears before "Profile B" in the rendered output.
        // TODO: [WARNING] This assertion only checks the `value` attribute of each <option>, not the
        // display text. A bug in the display format (e.g. rendering the profile ID instead of DisplayName,
        // or omitting the model/template-key segment) would pass this test undetected. Assert TextContent
        // as well to cover the full format specified in the issue.
        cut.FindAll("#profile-select option").Select(o => o.GetAttribute("value"))
            .Should().Equal("", ProfileA, ProfileB);
    }

    [Fact]
    public async Task ProfileA_LaunchesWithItsOwnModel()
    {
        var cut = Render<AgentChat>();
        await cut.InvokeAsync(() => cut.Find("select#profile-select").Change(ProfileA));
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("Launch")).Click());

        cut.WaitForAssertion(() => cut.Find(".chat-agent-info").TextContent.Should().Contain("Profile A · gpt-4o"),
            timeout: TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ProfileB_LaunchesWithItsOwnModel()
    {
        var cut = Render<AgentChat>();
        await cut.InvokeAsync(() => cut.Find("select#profile-select").Change(ProfileB));
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("Launch")).Click());

        cut.WaitForAssertion(() => cut.Find(".chat-agent-info").TextContent.Should().Contain("Profile B · claude-sonnet-4-5"),
            timeout: TimeSpan.FromSeconds(5));
    }
}

/// <summary>
/// Spec 053 req 6.1–6.4, D13: the model and effort come from selects, preselected from the global default route; the
/// launch sends them and the header names profile and model. The offered models depend on the chosen project.
/// </summary>
public class AgentChatModelSelectionTests : AgentChatTestBase
{
    private const string ProjectId = "6f1c2a9e-0000-0000-0000-0000000005c1";

    private static readonly UiChatProfile Claude = new(
        "claude-profile", "Claude dotnet", JobTemplateProviderType.Claude,
        ["auto", "claude-opus-5-5", "claude-sonnet-5-5"], ["auto", "low", "high", "max"], "claude-opus-5-5", "high");

    public AgentChatModelSelectionTests()
    {
        Services.AddTestAccess();
        Chat.Setup(c => c.GetOptionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatOptions([Claude], 120));
    }

    [Fact]
    public async Task ChoosingAProfile_OffersItsModelsAndEfforts_PreselectingTheDefaultRoutes()
    {
        var cut = Render<AgentChat>();
        cut.FindAll("#chat-model-select").Should().BeEmpty("no profile is chosen yet");

        await cut.InvokeAsync(() => cut.Find("select#profile-select").Change(Claude.Id));

        cut.FindAll("#chat-model-select option").Select(o => o.GetAttribute("value")).Should().Equal(Claude.Models);
        cut.FindAll("#chat-effort-select option").Select(o => o.GetAttribute("value")).Should().Equal(Claude.Efforts);
        cut.Find("#chat-model-select").GetAttribute("value").Should().Be("claude-opus-5-5");
        cut.Find("#chat-effort-select").GetAttribute("value").Should().Be("high");
        cut.Find("#chat-model-select option[value='auto']").TextContent.Should().Be("auto (the tool chooses)");
    }

    private static readonly UiChatProfile OpenCode = new(
        "opencode-profile", "OpenCode Go", JobTemplateProviderType.Opencode,
        ["auto", "opencode-go/deepseek-v4.1-flash", "opencode-go/kimi-k3"], ["auto"], "opencode-go/deepseek-v4.1-flash", "high",
        ModelEfforts: new Dictionary<string, IReadOnlyList<string>> { ["opencode-go/deepseek-v4.1-flash"] = ["auto", "low", "high", "max"] });

    [Fact]
    public async Task OpenCode_TheEffortsFollowTheChosenModel_AndAVariantTheNewModelLacksFallsBackToAuto()
    {
        Chat.Setup(c => c.GetOptionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatOptions([OpenCode], 120));
        var cut = Render<AgentChat>();
        await cut.InvokeAsync(() => cut.Find("select#profile-select").Change(OpenCode.Id));

        cut.FindAll("#chat-effort-select option").Select(o => o.GetAttribute("value")).Should().Equal("auto", "low", "high", "max");
        cut.Find("#chat-effort-select").GetAttribute("value").Should().Be("high");

        await cut.InvokeAsync(() => cut.Find("#chat-model-select").Change("opencode-go/kimi-k3"));

        cut.FindAll("#chat-effort-select option").Select(o => o.GetAttribute("value")).Should().Equal(["auto"]);
        cut.Find("#chat-effort-select").GetAttribute("value").Should().Be("auto");
    }

    [Fact]
    public async Task Launch_SendsTheChosenModelAndEffort_AndTheHeaderNamesProfileAndModel()
    {
        Chat.Setup(c => c.StartAsync(Claude.Id, null, "claude-sonnet-5-5", "max", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiChatSession(FakeAgentId, "claude-sonnet-5-5"));
        var cut = Render<AgentChat>();
        await cut.InvokeAsync(() => cut.Find("select#profile-select").Change(Claude.Id));
        await cut.InvokeAsync(() => cut.Find("#chat-model-select").Change("claude-sonnet-5-5"));
        await cut.InvokeAsync(() => cut.Find("#chat-effort-select").Change("max"));

        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("Launch Chat Pod")).Click());

        cut.WaitForAssertion(() => cut.Find(".chat-agent-info").TextContent.Should()
            .Contain($"Chatting with {FakeAgentId} · Claude dotnet · claude-sonnet-5-5"), timeout: TimeSpan.FromSeconds(5));
        Chat.Verify(c => c.StartAsync(Claude.Id, null, "claude-sonnet-5-5", "max", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ChoosingAProject_ReadsTheOptionsForThatProject()
    {
        // Req 6.2: the models of the chat project's repository rows count, and no other project's.
        Config.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([new UiProject(ProjectId, "Alpha", true)]);
        var cut = Render<AgentChat>();

        await cut.InvokeAsync(() => cut.Find("select#project-select-k8s").Change(ProjectId));

        Chat.Verify(c => c.GetOptionsAsync(ProjectId, It.IsAny<CancellationToken>()), Times.Once);
    }
}
