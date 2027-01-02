using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.TestUtilities;
using CodingAgent.Web.Ui;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for AgentProfileSection (spec 053 req 1.1–1.4): a profile is a job template, the settings of that
/// template's tool and MCP servers; profiles whose job template is missing are flagged.
/// </summary>
public class AgentProfileSectionComponentTests : BunitContext
{
    private const string KiroTemplate = "dotnet,kiro";
    private const string ClaudeTemplate = "claude,dotnet";
    private const string OpenCodeTemplate = "opencode,python";
    private const string TemplateWithoutTool = "notool";

    private static readonly UiJobTemplate[] JobTemplates =
    [
        new(ClaudeTemplate, JobTemplateProviderType.Claude),
        new(KiroTemplate, JobTemplateProviderType.Kiro),
        new(TemplateWithoutTool, ""),
        new(OpenCodeTemplate, JobTemplateProviderType.Opencode),
    ];

    private readonly Mock<IUiSettingsClient> _client = new();
    private AgentProfile? _saved;

    public AgentProfileSectionComponentTests()
    {
        Returns();
        _client.Setup(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()))
            .Callback<AgentProfile, CancellationToken>((p, _) => _saved = p)
            .Returns(Task.CompletedTask);
        _client.Setup(s => s.DeleteAgentProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    private void Returns(params AgentProfile[] profiles) =>
        _client.Setup(s => s.GetAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiAgentProfilesPage(profiles, JobTemplates));

    private IRenderedComponent<AgentProfileSection> RenderSection() =>
        Render<AgentProfileSection>(p => p.Add(s => s.ConfigClient, _client.Object));

    private static void OpenAddForm(IRenderedComponent<AgentProfileSection> cut) =>
        cut.FindAll("button").First(b => b.TextContent.Contains("Add agent profile")).Click();

    [Fact]
    public void WhenNoProfiles_ShowsTheEmptyMessage()
    {
        var cut = RenderSection();

        cut.Find("h2").TextContent.Should().Be("Profiles");
        cut.Markup.Should().Contain("No agent profiles configured").And.Contain("+ Add agent profile");
    }

    [Fact]
    public void WhileLoading_ShowsLoadingInsteadOfTheEmptyMessage()
    {
        _client.Setup(s => s.GetAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<UiAgentProfilesPage>().Task);

        var cut = RenderSection();

        cut.Markup.Should().Contain("Loading…").And.NotContain("No agent profiles configured").And.NotContain("+ Add agent profile");
    }

    [Fact]
    public void WhenTheLoadFails_ShowsTheErrorInsteadOfTheEmptyMessage()
    {
        _client.Setup(s => s.GetAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        var statuses = new List<(string Message, bool IsError)>();

        var cut = Render<AgentProfileSection>(p => p
            .Add(s => s.ConfigClient, _client.Object)
            .Add(s => s.OnShowStatus, Microsoft.AspNetCore.Components.EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        cut.Find("[data-testid='agent-profiles-load-error']").TextContent.Should().Be("Failed to load the agent profiles: boom");
        cut.Markup.Should().NotContain("No agent profiles configured").And.NotContain("+ Add agent profile");
        statuses.Should().BeEmpty();
    }

    [Fact]
    public void WhenAReloadAfterADeleteFails_KeepsTheListAndReportsThroughOnShowStatus()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "To Delete"));
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<AgentProfileSection>(p => p
            .Add(s => s.ConfigClient, _client.Object)
            .Add(s => s.OnShowStatus, Microsoft.AspNetCore.Components.EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));
        _client.Setup(s => s.GetAgentProfilesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("boom"));

        cut.Find(".btn-delete").Click();
        cut.Find(".agent-detail-confirm .btn-delete").Click();

        statuses.Should().Contain(("Failed to load profiles: boom", true));
        cut.Find("[data-testid='profile-row-p-1']").TextContent.Should().Contain("To Delete");
        cut.FindAll("[data-testid='agent-profiles-load-error']").Should().BeEmpty();
    }

    [Fact]
    public void Table_ShowsNameJobTemplateAndTool()
    {
        Returns(AgentRoutingTestData.Profile("p-1", ClaudeTemplate, "Claude dotnet"));

        var cut = RenderSection();

        cut.FindAll("th").Select(h => h.TextContent.Trim()).Should().Equal("Name", "Job template", "Credential", "MCP", "Actions");
        var row = cut.Find("[data-testid='profile-row-p-1']");
        row.TextContent.Should().Contain("Claude dotnet").And.Contain(ClaudeTemplate);
        row.QuerySelector("[data-testid='profile-tool']")!.TextContent.Should().Be("Claude Code");
        cut.FindAll("[data-testid='profile-missing-template']").Should().BeEmpty();
    }

    // Spec 056 req 1.5: the credential column, computed from the tool and the auth mode.
    [Theory]
    [InlineData("apiKey", "Claude API key")]
    [InlineData("subscription", "Claude subscription")]
    public void Table_ShowsTheCredentialOfEachProfile(string authMode, string expected)
    {
        Returns(AgentRoutingTestData.Profile("p-1", ClaudeTemplate, "Claude dotnet", settings: new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = authMode }));

        var cut = RenderSection();

        cut.Find("[data-testid='profile-row-p-1'] [data-testid='profile-credential']").TextContent.Should().Be(expected);
    }

    [Fact]
    public void AProfileWhoseJobTemplateIsMissing_IsFlagged()
    {
        // Req 1.4: for example after a Helm change.
        Returns(AgentRoutingTestData.Profile("p-1", "java,kiro", "Java agent"));

        var cut = RenderSection();

        cut.Find("[data-testid='profile-row-p-1'] [data-testid='profile-missing-template']").TextContent.Should().Be("Missing job template");
    }

    [Fact]
    public void AProfileOnAJobTemplateWithoutTool_IsFlagged()
    {
        Returns(AgentRoutingTestData.Profile("p-1", TemplateWithoutTool, "Toolless"));

        var cut = RenderSection();

        cut.Find("[data-testid='profile-row-p-1'] [data-testid='profile-no-tool']").TextContent.Should().Be("No tool");
    }

    [Fact]
    public void Form_OffersTheJobTemplatesWithTheirTool()
    {
        var cut = RenderSection();
        OpenAddForm(cut);

        cut.FindAll("[data-testid='profile-job-template'] option").Select(o => o.TextContent.Trim()).Should().Equal(
            "-- Select --", "claude,dotnet (Claude Code)", "dotnet,kiro (Kiro)", "notool (no tool)", "opencode,python (OpenCode)");
        cut.Markup.Should().NotContain("Match Labels").And.NotContain("Agent Provider Config").And.NotContain("Priority");
    }

    [Theory]
    [InlineData(KiroTemplate, "profile-agent-name")]
    [InlineData(OpenCodeTemplate, "profile-base-url")]
    [InlineData(ClaudeTemplate, "profile-auth-mode")]
    [InlineData(TemplateWithoutTool, "profile-no-tool-hint")]
    public void Form_ShowsTheSettingsOfTheChosenTemplatesTool(string jobTemplate, string shown)
    {
        string[] settings = ["profile-agent-name", "profile-base-url", "profile-auth-mode", "profile-no-tool-hint"];
        var cut = RenderSection();
        OpenAddForm(cut);

        cut.Find("[data-testid='profile-job-template']").Change(jobTemplate);

        foreach (var setting in settings)
            cut.FindAll($"[data-testid='{setting}']").Should().HaveCount(setting == shown ? 1 : 0, setting);
    }

    [Fact]
    public void Save_SendsTheJobTemplateAndTheToolsSettings()
    {
        var cut = RenderSection();
        OpenAddForm(cut);
        cut.FindAll("input[type='text']")[0].Change("Claude dotnet");
        cut.Find("[data-testid='profile-job-template']").Change(ClaudeTemplate);
        cut.Find("[data-testid='profile-auth-mode']").Change(ClaudeCodeAuthModes.Subscription);

        cut.Find("button.btn-save").Click();

        _saved.Should().NotBeNull();
        _saved!.DisplayName.Should().Be("Claude dotnet");
        _saved.JobTemplate.Should().Be(ClaudeTemplate);
        _saved.Settings.Should().Equal(new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.Subscription });
    }

    [Fact]
    public void Edit_KeepsTheMcpConfigPath_WhichIsNotOnTheForm()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "Kiro dotnet", settings: new Dictionary<string, string>
        {
            [ProviderSettingKeys.AgentName] = "reviewer",
            [ProviderSettingKeys.McpConfigPath] = "/home/ubuntu/custom/mcp.json",
        }));
        var cut = RenderSection();

        cut.Find(".btn-edit").Click();
        cut.Find("[data-testid='profile-agent-name']").GetAttribute("value").Should().Be("reviewer");
        cut.Find("button.btn-save").Click();

        _saved!.Id.Should().Be("p-1");
        _saved.Settings.Should().Equal(new Dictionary<string, string>
        {
            [ProviderSettingKeys.AgentName] = "reviewer",
            [ProviderSettingKeys.McpConfigPath] = "/home/ubuntu/custom/mcp.json",
        });
    }

    [Fact]
    public void Save_WithoutAJobTemplate_IsRefusedInTheForm()
    {
        var cut = RenderSection();
        OpenAddForm(cut);
        cut.FindAll("input[type='text']")[0].Change("No template");

        cut.Find("button.btn-save").Click();

        cut.Markup.Should().Contain("Job Template is required.");
        _saved.Should().BeNull();
    }

    [Fact]
    public void ARefusedSave_ShowsTheApisReason()
    {
        _client.Setup(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Another agent profile is named 'Kiro dotnet'."));
        var cut = RenderSection();
        OpenAddForm(cut);
        cut.FindAll("input[type='text']")[0].Change("Kiro dotnet");
        cut.Find("[data-testid='profile-job-template']").Change(KiroTemplate);

        cut.Find("button.btn-save").Click();

        cut.Find(".status-error").TextContent.Should().Contain("Another agent profile is named 'Kiro dotnet'.");
    }

    [Fact]
    public void Form_ShowsTheMcpServerSection()
    {
        var cut = RenderSection();
        OpenAddForm(cut);

        cut.Markup.Should().Contain("MCP Servers").And.Contain("+ Add MCP Server");
    }

    [Fact]
    public void McpHeadersPlaceholder_ShowsLineBreaks()
    {
        // An "&#10;" entity in an attribute of a rendered element is not decoded, so it would show as text.
        var cut = RenderSection();
        OpenAddForm(cut);
        cut.FindAll("button").First(b => b.TextContent.Contains("+ Add MCP Server")).Click();

        cut.FindAll("select").First(s => s.InnerHtml.Contains("HTTP (URL-based)")).Change("http");

        Assert.Equal("Authorization=Bearer mytoken\nX-Org=myorg", cut.Find("textarea").GetAttribute("placeholder"));
    }

    [Fact]
    public void ClickCancel_HidesTheForm()
    {
        var cut = RenderSection();
        OpenAddForm(cut);

        cut.FindAll("button").First(b => b.TextContent.Contains("Cancel")).Click();

        cut.Markup.Should().NotContain("Display Name");
    }

    [Fact]
    public void DeleteProfile_ShowsConfirmation()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "To Delete"));
        var cut = RenderSection();

        cut.Find(".btn-delete").Click();

        cut.Markup.Should().Contain("Delete profile").And.Contain("To Delete");
    }

    [Fact]
    public void ProfileWithMcpServers_ShowsTheCountOfEnabledOnes()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "With MCP", mcpServers:
        [
            new McpServerConfig { Name = "context7", Command = "uvx" },
            new McpServerConfig { Name = "disabled", Command = "x", Disabled = true },
        ]));

        var cut = RenderSection();

        Assert.Contains(cut.FindAll("td"), c => c.TextContent.Trim() == "1");
    }

    /// <summary>Regression test: NullReferenceException when AgentProfile.McpServers is null.</summary>
    [Fact]
    public void ProfileList_WhenMcpServersIsNull_RendersWithoutException()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "Legacy Profile") with { McpServers = null! });

        var cut = RenderSection();

        Assert.Contains("Legacy Profile", cut.Markup);
        Assert.Contains(cut.FindAll("td"), c => c.TextContent.Trim() == "0");
    }

    /// <summary>Regression test: NullReferenceException in EditProfile when McpServerConfig.Headers or Env is null.</summary>
    [Fact]
    public void EditProfile_WhenServerHasNullHeadersAndEnv_OpensFormWithoutException()
    {
        var serverWithNullFields = new McpServerConfig { Name = "legacy-server", Type = "stdio", Command = "uvx" } with
        { Headers = null!, Env = null! };
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "Profile With Legacy Server", mcpServers: [serverWithNullFields]));
        var cut = RenderSection();

        cut.Find(".btn-edit").Click();

        Assert.Contains("Edit", cut.Markup);
    }

    /// <summary>A stdio server whose arguments contain spaces, and an sse server: both were changed by every save.</summary>
    private static McpServerConfig[] ServersTheFormTextUsedToChange() =>
    [
        new McpServerConfig
        {
            Name = "remote",
            Command = "npx",
            Args = ["-y", "mcp-remote", "--header", "Authorization: Bearer x"],
            Env = new Dictionary<string, string> { ["TOKEN"] = "****" },
            AutoApprove = ["search"],
            Disabled = true,
        },
        new McpServerConfig
        {
            Name = "events",
            Type = "sse",
            Url = "https://mcp.example.test/sse",
            Headers = new Dictionary<string, string> { ["Authorization"] = "****" },
        },
    ];

    [Fact]
    public void Save_WithoutOpeningAServer_SendsTheServersUnchanged()
    {
        var servers = ServersTheFormTextUsedToChange();
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "With MCP", mcpServers: [.. servers]));
        var cut = RenderSection();

        cut.Find(".btn-edit").Click();
        cut.Find("button.btn-save").Click();

        _saved!.McpServers.Should().BeEquivalentTo(servers, o => o.WithStrictOrdering());
    }

    [Fact]
    public void EditMcpServer_SseServer_ShowsUrlAndHeadersAndKeepsThem()
    {
        var server = new McpServerConfig
        {
            Name = "events",
            Type = "sse",
            Url = "https://mcp.example.test/sse",
            Headers = new Dictionary<string, string> { ["Authorization"] = "****" },
            AutoApprove = ["search"],
        };
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "With MCP", mcpServers: [server]));
        var cut = RenderSection();

        cut.Find(".btn-edit").Click();
        cut.FindAll("button.btn-edit").Last().Click();

        cut.Find("option[value='sse']").TextContent.Should().Be("SSE (URL-based)");
        cut.FindAll("input").Should().ContainSingle(i => i.GetAttribute("value") == server.Url);
        cut.FindAll("button").First(b => b.TextContent.Contains("Save Server")).Click();
        cut.Find("button.btn-save").Click();
        _saved!.McpServers.Should().BeEquivalentTo([server], o => o.WithStrictOrdering());
    }

    [Theory]
    [InlineData("a", new[] { "b-edited", "c" })]
    [InlineData("b", new[] { "a", "c" })]
    [InlineData("c", new[] { "a", "b-edited" })]
    public void RemoveMcpServer_WhileAServerFormIsOpen_SavesTheFormOnlyToTheServerItWasOpenedFor(
        string removed, string[] expected)
    {
        McpServerConfig[] servers =
        [
            new McpServerConfig { Name = "a", Command = "uvx" },
            new McpServerConfig { Name = "b", Command = "uvx", AutoApprove = ["b-tool"] },
            new McpServerConfig { Name = "c", Command = "uvx", AutoApprove = ["c-tool"] },
        ];
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "With MCP", mcpServers: [.. servers]));
        var cut = RenderSection();
        cut.Find(".btn-edit").Click();
        AngleSharp.Dom.IElement ServerButton(string name, string selector) => cut.FindAll("tbody tr")
            .Single(r => r.QuerySelector("td")!.TextContent == name)
            .QuerySelector(selector)!;

        ServerButton("b", ".btn-edit").Click();
        cut.Find("input[placeholder='e.g. context7']").Change("b-edited");
        ServerButton(removed, ".btn-delete").Click();
        var saveServer = cut.FindAll("button").Where(b => b.TextContent.Contains("Save Server")).ToList();
        saveServer.Should().HaveCount(removed == "b" ? 0 : 1);
        saveServer.ForEach(b => b.Click());
        cut.Find("button.btn-save").Click();

        _saved!.McpServers.Select(s => s.Name).Should().Equal(expected);
        _saved.McpServers.Should().OnlyContain(s => s.Name == "a" || s.AutoApprove.Single() == $"{s.Name[0]}-tool");
    }

    [Fact]
    public void EditAnotherProfile_ClosesTheOpenServerForm()
    {
        Returns(
            AgentRoutingTestData.Profile("p-1", KiroTemplate, "First", mcpServers: [new McpServerConfig { Name = "context7", Command = "uvx" }]),
            AgentRoutingTestData.Profile("p-2", KiroTemplate, "Second", mcpServers: [new McpServerConfig { Name = "search", Command = "npx" }]));
        var cut = RenderSection();
        cut.Find("[data-testid='profile-row-p-1'] .btn-edit").Click();
        cut.FindAll("button.btn-edit").Last().Click();
        cut.FindAll("button").Should().Contain(b => b.TextContent == "Save Server");

        cut.Find("[data-testid='profile-row-p-2'] .btn-edit").Click();

        cut.FindAll("tbody tr td:first-child").Select(c => c.TextContent).Should().Equal("First", "Second", "search");
        cut.FindAll("button").Should().NotContain(b => b.TextContent == "Save Server");
        cut.FindAll("button").Should().Contain(b => b.TextContent == "+ Add MCP Server");
    }

    [Fact]
    public void AddProfile_StartsWithTheServerFormClosed()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "First"));
        var cut = RenderSection();
        cut.Find("[data-testid='profile-row-p-1'] .btn-edit").Click();
        cut.FindAll("button").First(b => b.TextContent.Contains("+ Add MCP Server")).Click();
        cut.FindAll("button").Should().Contain(b => b.TextContent == "Save Server");
        // The profile form's Cancel comes after the server form's.
        cut.FindAll("button.btn-cancel").Last().Click();

        OpenAddForm(cut);

        cut.FindAll("button").Should().NotContain(b => b.TextContent == "Save Server");
        cut.FindAll("button").Should().Contain(b => b.TextContent == "+ Add MCP Server");
    }

    [Fact]
    public void AddMcpServer_ArgumentsAreOnePerLine()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "With MCP"));
        var cut = RenderSection();
        cut.Find(".btn-edit").Click();
        cut.FindAll("button").First(b => b.TextContent.Contains("+ Add MCP Server")).Click();

        cut.Find("input[placeholder='e.g. context7']").Change("remote");
        cut.Find("input[placeholder='e.g. uvx']").Change("npx");
        cut.Find("[data-testid='mcp-args']").Input("--header\nAuthorization: Bearer x");
        cut.FindAll("button").First(b => b.TextContent.Contains("Save Server")).Click();
        cut.Find("button.btn-save").Click();

        _saved!.McpServers[0].Args.Should().Equal("--header", "Authorization: Bearer x");
    }

    [Fact]
    public async Task Save_WhilePending_DisablesSaveAndIgnoresASecondDispatch()
    {
        Returns();
        var pending = new TaskCompletionSource();
        _client.Setup(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection();

        await ConfigSectionTestSupport.PendingSaveDisablesSaveAndBlocksASecondDispatch(
            cut, FillValidProfileForm, () => pending.SetResult());

        _client.Verify(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Save_Fails_SaveIsEnabledAgainAndAnotherSaveCanBeSent()
    {
        var pending = new TaskCompletionSource();
        _client.Setup(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection();

        await ConfigSectionTestSupport.SaveFailureReleasesTheGuardAndAllowsAnotherSave(
            cut, FillValidProfileForm, () => pending.SetException(new HttpRequestException("boom")));

        _client.Verify(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public void Save_WithoutADisplayName_IsRefusedInTheForm()
    {
        var cut = RenderSection();
        OpenAddForm(cut);
        cut.Find("[data-testid='profile-job-template']").Change(KiroTemplate);

        cut.Find("button.btn-save").Click();

        cut.Markup.Should().Contain("Display Name is required.");
        _saved.Should().BeNull();
        _client.Verify(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_Fails_ClosesTheConfirmationAndReportsThroughOnShowStatus()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "To Delete"));
        var pending = new TaskCompletionSource();
        _client.Setup(s => s.DeleteAgentProfileAsync("p-1", It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<AgentProfileSection>(p => p
            .Add(s => s.ConfigClient, _client.Object)
            .Add(s => s.OnShowStatus, Microsoft.AspNetCore.Components.EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        await ConfigSectionTestSupport.DeleteFirstRowAndConfirmWhilePending(
            cut, () => pending.SetException(new HttpRequestException("boom")));

        ConfigSectionTestSupport.AssertDeleteFailedAndConfirmationClosed(cut, statuses, "To Delete");
    }

    [Fact]
    public void Delete_Cancel_HidesTheConfirmationAndSendsNoRequest()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "To Keep"));
        var cut = RenderSection();

        ConfigSectionTestSupport.CancelDeleteConfirmation(cut);

        _client.Verify(s => s.DeleteAgentProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Save_FinishingAfterAnotherProfileOpened_LeavesThatProfileOpen()
    {
        Returns(
            AgentRoutingTestData.Profile("p-1", KiroTemplate, "First"),
            AgentRoutingTestData.Profile("p-2", KiroTemplate, "Second"));
        var pending = new TaskCompletionSource();
        _client.Setup(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()))
            .Callback<AgentProfile, CancellationToken>((profile, _) => _saved = profile)
            .Returns(pending.Task);
        var cut = RenderSection();

        await ConfigSectionTestSupport.SaveEndingAfterCancelAndAnotherEntryOpened(
            cut, () => pending.SetResult(), "Second");

        _saved!.Id.Should().Be("p-1");
    }

    [Fact]
    public async Task Save_FailingAfterAnotherProfileOpened_ReportsItWithoutMarkingThatProfile()
    {
        Returns(
            AgentRoutingTestData.Profile("p-1", KiroTemplate, "First"),
            AgentRoutingTestData.Profile("p-2", KiroTemplate, "Second"));
        var pending = new TaskCompletionSource();
        _client.Setup(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<AgentProfileSection>(p => p
            .Add(s => s.ConfigClient, _client.Object)
            .Add(s => s.OnShowStatus, Microsoft.AspNetCore.Components.EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        await ConfigSectionTestSupport.SaveEndingAfterCancelAndAnotherEntryOpened(
            cut, () => pending.SetException(new HttpRequestException("boom")), "Second");

        Assert.Contains(("First: Failed to save: boom", true), statuses);
    }

    [Fact]
    public async Task Save_FailingAfterCancel_ReportsItWithNoFormOpen()
    {
        Returns(AgentRoutingTestData.Profile("p-1", KiroTemplate, "First"));
        var pending = new TaskCompletionSource();
        _client.Setup(s => s.SaveAgentProfileAsync(It.IsAny<AgentProfile>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<AgentProfileSection>(p => p
            .Add(s => s.ConfigClient, _client.Object)
            .Add(s => s.OnShowStatus, Microsoft.AspNetCore.Components.EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        await ConfigSectionTestSupport.SaveEndingAfterCancelWithoutAnotherEntryOpened(
            cut, () => pending.SetException(new HttpRequestException("boom")));

        Assert.Contains(("First: Failed to save: boom", true), statuses);
    }

    private static void FillValidProfileForm(IRenderedComponent<AgentProfileSection> cut)
    {
        cut.FindAll(".provider-form input[type='text']")[0].Change("New profile");
        cut.Find(".provider-form [data-testid='profile-job-template']").Change(KiroTemplate);
    }
}
