using AwesomeAssertions;
using Bunit;
using CodingAgent.Api.Triage;
using CodingAgent.Contracts.Ui;
using CodingAgent.Web.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using CodingAgent.Web.TestUtilities;
using CodingAgent.Web.UnitTests.Auth;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using static CodingAgent.Web.UnitTests.Components.TriageTestData;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>The triage list (spec 050, B1) and the new-triage form (B2).</summary>
public class TriageListAndFormComponentTests : BunitContext
{
    private readonly Mock<IUiTriageClient> _triages = new();
    private readonly Mock<IUiConfigClient> _config = new();
    private readonly CockpitState _state = new();
    private readonly List<TriageListQuery> _queries = [];

    private static readonly PipelineProject Shop = new()
    {
        Id = ShopProjectId,
        Name = "Shop",
        Enabled = true,
        TemplateIds = ["t1", "t2"],
        McpServers = [new McpServerConfig { Name = "grafana" }],
    };
    private static readonly PipelineProject Billing = new() { Id = OtherProjectId, Name = "Billing", Enabled = true };
    private static readonly List<PipelineJobTemplate> ShopTemplates =
    [
        new() { Id = "t1", Name = "storefront-web", IssueProviderId = "ip-1", RepoProviderId = "rp-1", Enabled = true },
        new() { Id = "t2", Name = "checkout-api", IssueProviderId = "ip-2", RepoProviderId = "rp-2", Enabled = true },
    ];
    private static readonly List<AgentProfile> Profiles =
    [
        AgentRoutingTestData.Profile("p1", displayName: "default",
            mcpServers: [new McpServerConfig { Name = "sonarqube" }, new McpServerConfig { Name = "grafana" }]),
    ];

    public TriageListAndFormComponentTests()
    {
        _triages.Setup(t => t.ListAsync(It.IsAny<TriageListQuery>(), It.IsAny<CancellationToken>()))
            .Callback((TriageListQuery q, CancellationToken _) => _queries.Add(q))
            .ReturnsAsync(new TriageListPage());
        _triages.Setup(t => t.FindSimilarAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        // Spec 051 2.7: the API builds the preview; here the same builder answers from the arranged data.
        _triages.Setup(t => t.GetPreviewAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((string projectId, string? startIn, CancellationToken _) => Task.FromResult(projectId == ShopProjectId
                ? TriagePreviewBuilder.Build(Shop, ShopTemplates, startIn, Profiles, AgentRoutingTestData.Routing("p1"), AgentRoutingTestData.ToolsByKey(), new PipelineConfiguration())
                : TriagePreviewBuilder.Build(Billing, [], startIn, Profiles, AgentRoutingTestData.Routing("p1"), AgentRoutingTestData.ToolsByKey(), new PipelineConfiguration())));
        _config.Setup(c => c.GetPipelineSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiPipelineSettings(3, new PipelineConfiguration().TriageRetentionDays));
        _config.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([
            new UiProject(ShopProjectId, "Shop", true),
            new UiProject(OtherProjectId, "Billing", true),
        ]);
        _config.Setup(c => c.GetTemplatesAsync(ShopProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShopTemplates.Select(t => new UiTemplate(t.Id, t.Name, t.Enabled)).ToList());
        _config.Setup(c => c.GetTemplatesAsync(OtherProjectId, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        _state.SetProject(ShopProjectId, "Shop");
        Services.AddSingleton(_triages.Object);
        Services.AddSingleton(_config.Object);
        Services.AddSingleton(_state);
        Services.AddSingleton(Mock.Of<IJSRuntime>());
    }

    private void ListReturns(params TriageListItem[] items) =>
        _triages.Setup(t => t.ListAsync(It.Is<TriageListQuery>(q => q.PageSize > 1), It.IsAny<CancellationToken>()))
            .Callback((TriageListQuery q, CancellationToken _) => _queries.Add(q))
            .ReturnsAsync(new TriageListPage { Items = items, Total = items.Length });

    // ── List ─────────────────────────────────────────────────────────────────

    [Fact]
    public void List_ShowsStatusVerdictIssuesAndSource()
    {
        ListReturns(
            ListItem(TriageStatus.NeedsReview, "Orders stuck in Pending", verdict: TriageVerdict.CauseFound, drafts: 3),
            ListItem(TriageStatus.IssuesCreated, "Search ignores umlauts", TriageSource.Issue, TriageVerdict.CauseFound, 1, 1,
                issueUrl: "https://github.com/acme/web/issues/431"));
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));

        var cut = Render<Triage>();

        var rows = cut.FindAll("[data-testid='triage-row']");
        rows.Should().HaveCount(2);
        rows[0].TextContent.Should().Contain("RCA ready").And.Contain("Cause found · high").And.Contain("0 of 3").And.Contain("Operator · anna");
        rows[1].QuerySelector("a[target='_blank']")!.GetAttribute("href").Should().Be("https://github.com/acme/web/issues/431");
        rows[0].QuerySelector("a.triage-row-title")!.GetAttribute("href").Should().StartWith("triage/");
        // Cost/token column shows the latest usage for the first row (188.0K tokens).
        rows[0].QuerySelector("[data-testid='usage-cost']")!.TextContent.Should().Be("188.0K tokens");
    }

    [Fact]
    public void List_EpicCheck_ReadsGapsToReview()
    {
        ListReturns(
            AsEpicCheck(ListItem(TriageStatus.NeedsReview, "Export epic", TriageSource.Issue, TriageVerdict.GapsFound)),
            AsEpicCheck(ListItem(TriageStatus.NeedsReview, "Search epic", TriageSource.Issue, TriageVerdict.GapsFound, drafts: 2)),
            ListItem(TriageStatus.NeedsReview, "Orders stuck", verdict: TriageVerdict.CauseFound),
            AsEpicCheck(ListItem(TriageStatus.GoalsMet, "Login epic", TriageSource.Issue, TriageVerdict.GoalsMet)));
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));

        var cut = Render<Triage>();

        var rows = cut.FindAll("[data-testid='triage-row']");
        rows.Select(r => r.QuerySelector("td .triage-pill")!.TextContent.Trim())
            .Should().Equal("Gaps to review", "Gaps to review", "RCA ready", "Goals met");
        rows.Select(r => r.QuerySelector(".triage-row-sub")!.TextContent).Should().Equal(
            "Attempt 1 · gaps to review", "Attempt 1 · 2 issue drafts to review", "Attempt 1 · RCA to review", "Attempt 1 · every goal is met");
        rows[0].TextContent.Should().NotContain("RCA");
        rows[1].TextContent.Should().NotContain("RCA");
        rows[3].TextContent.Should().NotContain("RCA");
    }

    [Fact]
    public void List_QueriesTheSelectedProjectAndTheChosenTab()
    {
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));
        var cut = Render<Triage>();
        _queries.Clear();

        cut.Find("[data-testid='triage-tab-need-you']").Click();

        _queries.Should().Contain(q => q.Tab == TriageListTab.NeedYou && q.PageSize > 1 && q.ProjectId == ShopProjectId);
    }

    [Fact]
    public void List_AllProjectsScope_QueriesWithoutAProject()
    {
        _state.SetProject("", null);
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));

        Render<Triage>();

        _queries.Should().NotBeEmpty().And.OnlyContain(q => q.ProjectId == null);
    }

    [Theory]
    [InlineData(AccessRole.Operator, true)]
    [InlineData(AccessRole.ReadOnly, false)]
    public void List_NewTriageButton_OnlyForOperators(AccessRole role, bool shown)
    {
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, role)));

        var cut = Render<Triage>();

        cut.FindAll("[data-testid='triage-new']").Should().HaveCount(shown ? 1 : 0);
    }

    [Fact]
    public void List_TableHasTriageListTableClass()
    {
        ListReturns(ListItem(TriageStatus.NeedsReview, "Orders stuck in Pending"));
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.ReadOnly)));

        var cut = Render<Triage>();

        cut.Find("[data-testid='triage-table']").GetAttribute("class").Should().Contain("triage-list-table");
    }

    [Fact]
    public void List_ActionsDiv_HasTriagePageActionsClass()
    {
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));

        var cut = Render<Triage>();

        cut.FindAll(".triage-page-actions").Should().HaveCount(1);
        cut.Find(".triage-page-actions [data-testid='triage-new']");
    }

    // ── New ──────────────────────────────────────────────────────────────────

    [Fact]
    public void New_ShowsWhatTheAgentWillUse()
    {
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));

        var cut = Render<TriageNew>();

        var preview = cut.Find("[data-testid='triage-preview']").TextContent;
        preview.Should().Contain("checkout-api").And.Contain("runs the job").And.Contain("storefront-web").And.Contain("read-only");
        preview.Should().Contain("grafana").And.Contain("project").And.Contain("sonarqube").And.Contain("profile");
        cut.FindAll("[data-testid='triage-preview-problem']").Should().BeEmpty();

        var context = cut.FindAll(".triage-list li").Select(li => li.TextContent).ToList();
        context.Should().ContainSingle(line => line.StartsWith("Open issues, ")).Which.Should().EndWith("≤ 50 each");
        context.Should().Contain("Recently closed issues≤ 200 each");
    }

    [Fact]
    public void New_StartInChangesTheExecutor()
    {
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));
        var cut = Render<TriageNew>();

        cut.Find("[data-testid='triage-start']").Change("t1");

        var first = cut.Find("[data-testid='triage-preview'] .triage-list li").TextContent;
        first.Should().Contain("storefront-web").And.Contain("runs the job");
    }

    [Fact]
    public void New_OnlyProjectsTheUserOperates_AreOffered()
    {
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator), (OtherProjectId, AccessRole.ReadOnly)));

        var cut = Render<TriageNew>();

        cut.FindAll("[data-testid='triage-project'] option").Select(o => o.TextContent).Should().Equal("Shop");
    }

    [Fact]
    public void New_ProjectWithoutAnEnabledTemplate_CannotStart()
    {
        _state.SetProject(OtherProjectId, "Billing");
        Services.AddTestAccess(TestAccess.Scoped((OtherProjectId, AccessRole.Operator)));
        var cut = Render<TriageNew>();

        cut.Find("[data-testid='triage-title']").Input("Invoices missing");
        cut.Find("[data-testid='triage-happened']").Input("No invoice mail");
        cut.Find("[data-testid='triage-expected']").Input("A mail per order");

        cut.Find("[data-testid='triage-preview-problem']").TextContent.Should().Contain("no enabled template");
        cut.Find("[data-testid='triage-start-button']").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void New_Start_CreatesTheTriageAndOpensIt()
    {
        var created = Detail(OperatorRecord(ShopProjectId));
        _triages.Setup(t => t.CreateAsync(It.IsAny<CreateTriageRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(created);
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));
        var cut = Render<TriageNew>();

        cut.Find("[data-testid='triage-title']").Input("Checkout returns 502");
        cut.Find("[data-testid='triage-happened']").Input("One in five checkouts fails");
        cut.Find("[data-testid='triage-expected']").Input("Checkout completes");
        cut.Find("[data-testid='triage-start']").Change("t1");
        cut.Find("form").Submit();

        _triages.Verify(t => t.CreateAsync(It.Is<CreateTriageRequest>(r =>
                r.ProjectId == ShopProjectId
                && r.Request.Title == "Checkout returns 502"
                && r.Request.StartInTemplateId == "t1"
                && r.Request.From != null && r.Request.Until == null),
            It.IsAny<CancellationToken>()), Times.Once);
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"triage/{TriageId}");
    }

    [Fact]
    public void New_TitleShowsSimilarTriages()
    {
        _triages.Setup(t => t.FindSimilarAsync(ShopProjectId, "Checkout returns 502", It.IsAny<CancellationToken>()))
            .ReturnsAsync([ListItem(TriageStatus.Duplicate, "Payment page timeout")]);
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));
        var cut = Render<TriageNew>();

        cut.Find("[data-testid='triage-title']").Input("Checkout returns 502");
        cut.Find("[data-testid='triage-title']").Blur();

        cut.Find("[data-testid='triage-similar']").TextContent.Should().Contain("Payment page timeout").And.Contain("Duplicate");
    }

    [Fact]
    public void New_SimilarEpicCheck_ReadsGapsToReview()
    {
        var epic = AsEpicCheck(ListItem(TriageStatus.NeedsReview, "Export epic", TriageSource.Issue));
        var bug = ListItem(TriageStatus.NeedsReview, "Payment page timeout");
        _triages.Setup(t => t.FindSimilarAsync(ShopProjectId, "Checkout returns 502", It.IsAny<CancellationToken>()))
            .ReturnsAsync([epic, bug]);
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));
        var cut = Render<TriageNew>();

        cut.Find("[data-testid='triage-title']").Input("Checkout returns 502");
        cut.Find("[data-testid='triage-title']").Blur();

        var epicEntry = cut.Find($"[data-testid='triage-similar'] a[href='triage/{epic.Id}']");
        epicEntry.QuerySelector(".triage-pill")!.TextContent.Should().Be("Gaps to review");
        epicEntry.TextContent.Should().NotContain("RCA");
        cut.Find($"[data-testid='triage-similar'] a[href='triage/{bug.Id}'] .triage-pill").TextContent.Should().Be("RCA ready");
    }

    [Fact]
    public void New_ApiRefusal_IsShown()
    {
        _triages.Setup(t => t.CreateAsync(It.IsAny<CreateTriageRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("'x' is not an enabled template of the project"));
        Services.AddTestAccess(TestAccess.Scoped((ShopProjectId, AccessRole.Operator)));
        var cut = Render<TriageNew>();

        cut.Find("[data-testid='triage-title']").Input("t");
        cut.Find("[data-testid='triage-happened']").Input("w");
        cut.Find("[data-testid='triage-expected']").Input("e");
        cut.Find("form").Submit();

        cut.Find("[data-testid='triage-new-error']").TextContent.Should().Contain("not an enabled template");
    }
}
