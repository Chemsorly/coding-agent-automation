using CodingAgent.Pipeline.Models;
using CodingAgent.Web.E2ETests.Infrastructure;
using CodingAgent.Web.E2ETests.PageObjects;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// Spec 049 Req 12.5: sign-in through the real login form, and what principals other than the
/// local admin see. Each test opens its own browser context without the shared admin session.
/// </summary>
[Trait("Category", "E2E")]
[Trait("Feature", "IAM")]
[Collection(E2ECollection.Name)]
public sealed partial class AccessControlTests : IAsyncLifetime
{
    private readonly E2EFixture _fixture;
    private IBrowserContext? _context;
    private IPage _page = null!;

    public AccessControlTests(E2EFixture fixture) => _fixture = fixture;

    private static readonly PageWaitForURLOptions CommitOnly = new() { WaitUntil = WaitUntilState.Commit, Timeout = 30_000 };

    private string BaseUrl => _fixture.ServerAddress;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAllAsync();
        var browser = await _fixture.GetBrowserAsync();
        _context = await browser.NewContextAsync();
        _page = await _context.NewPageAsync();
    }

    public async Task DisposeAsync()
    {
        if (_context is not null)
            await _context.DisposeAsync();
    }

    [Fact]
    public async Task Anonymous_IsSentToLogin_SignsIn_LandsOnRequestedPage_AndLogsOut()
    {
        await _page.GotoAsync($"{BaseUrl}/runs");
        await _page.WaitForURLAsync(url => url.Contains("/login"));
        Assert.Contains("returnUrl=%2Fruns", _page.Url);

        // Wait for the redirect to commit, not for the WASM page's load event: under CI load that event can take
        // longer than the 30 s default (same as E2EFixture.SignInAsync). The next assertion waits for the page itself.
        await _page.FillAsync("[data-testid=login-password]", E2EWebApplicationFactory.TestAdminPassword);
        var landedOnRuns = _page.WaitForURLAsync(url => url.EndsWith("/runs"), CommitOnly);
        await _page.ClickAsync("[data-testid=login-submit]");
        await landedOnRuns;

        await Assertions.Expect(_page.Locator("[data-testid=user-menu-name]")).ToHaveTextAsync("admin");
        await _page.ClickAsync("[data-testid=user-menu] summary");
        var backOnLogin = _page.WaitForURLAsync(url => url.Contains("/login"), CommitOnly);
        await _page.ClickAsync("[data-testid=logout-button]");
        await backOnLogin;

        await _page.GotoAsync($"{BaseUrl}/overview");
        await _page.WaitForURLAsync(url => url.Contains("/login"));
    }

    [Fact]
    public async Task WrongPassword_ShowsGenericError()
    {
        await _page.GotoAsync($"{BaseUrl}/login");
        await _page.FillAsync("[data-testid=login-password]", "not-the-password");
        await _page.ClickAsync("[data-testid=login-submit]");

        await Assertions.Expect(_page.Locator("[data-testid=login-error]")).ToHaveTextAsync("Invalid username or password");
    }

    [Fact]
    public async Task GlobalReader_SeesNoSettings_AndGetsAccessDeniedThere()
    {
        await _page.GotoAsync(E2ETestSignIn.SignInUrl(BaseUrl, E2ETestSignIn.ReaderUser));
        await _page.GotoAsync($"{BaseUrl}/overview");
        await Assertions.Expect(_page.Locator("[data-testid=user-menu-name]")).ToHaveTextAsync(E2ETestSignIn.ReaderUser);

        await Assertions.Expect(_page.Locator(".cockpit-nav-link[aria-label='Settings']")).ToHaveCountAsync(0);
        await Assertions.Expect(_page.Locator(".cockpit-nav-link[aria-label='Fleet']")).ToHaveCountAsync(1);

        await _page.GotoAsync($"{BaseUrl}/settings");
        await Assertions.Expect(_page.Locator("[data-testid=access-denied]")).ToContainTextAsync("Access denied");
    }

    [Fact]
    public async Task GlobalReader_GetsNoWorkActions()
    {
        var pendingId = await SeedPendingItemAsync("3201");
        await _page.GotoAsync(E2ETestSignIn.SignInUrl(BaseUrl, E2ETestSignIn.ReaderUser));
        await _page.GotoAsync($"{BaseUrl}/work");

        await Assertions.Expect(_page.Locator($"[data-testid='priority-readonly-{pendingId}']")).ToBeVisibleAsync();
        await Assertions.Expect(_page.Locator("input.priority-input")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task ScopedOperator_SeesOnlyItsProject_AndNoAllProjectsOption()
    {
        await _page.GotoAsync(E2ETestSignIn.SignInUrl(BaseUrl, "alice", E2ETestSignIn.TeamGroup));
        await _page.GotoAsync($"{BaseUrl}/overview");

        var options = _page.Locator(".cockpit-project-switcher option");
        await Assertions.Expect(options).ToHaveCountAsync(1);
        await Assertions.Expect(options.First).ToHaveTextAsync("E2E Team");
        await Assertions.Expect(_page.Locator(".cockpit-nav-link[aria-label='Fleet']")).ToHaveCountAsync(0);
        await Assertions.Expect(_page.Locator(".cockpit-nav-link[aria-label='Agent Chat']")).ToHaveCountAsync(1);
    }

    [Fact]
    public async Task ScopedOperator_ProfileNamesItsProject_ThroughTheApiAsThatUser()
    {
        // Spec 051: the web host signs a user token, the real API checks it on /api/ui/me and
        // resolves the bound project ID to its name. A rejected token would leave IDs only.
        await _page.GotoAsync(E2ETestSignIn.SignInUrl(BaseUrl, "alice", E2ETestSignIn.TeamGroup));
        await _page.WaitForURLAsync(url => url.EndsWith("/user"));

        await Assertions.Expect(_page.Locator("[data-testid=profile-bindings]"))
            .ToContainTextAsync($"Project E2E Team ({E2ETestSignIn.TeamProjectId})");
        await Assertions.Expect(_page.Locator("[data-testid=profile-projects-unavailable]")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task ProjectAdmin_SavesTheProjectAndARepositorysBehaviour_ThroughTheApiAsThatUser()
    {
        // #3577: the web host signs the project admin role into the user token, and the real API takes
        // the project page's and the Behaviour card's saves from it.
        var templateId = Guid.NewGuid().ToString();
        await _fixture.ConfigStore.SaveTemplateAsync(E2ETestSignIn.TeamProjectId, new PipelineJobTemplate
        {
            Id = templateId,
            Name = "Team repo",
            IssueProviderId = "issue-e2e",
            RepoProviderId = "repo-e2e",
            Enabled = true,
        }, CancellationToken.None);
        await _page.GotoAsync(E2ETestSignIn.SignInUrl(BaseUrl, "dana", E2ETestSignIn.TeamAdminGroup));

        await _page.GotoAsync($"{BaseUrl}/projects/{E2ETestSignIn.TeamProjectId}");
        var description = _page.Locator(".settings-section textarea").First;
        await description.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 15_000 });
        await description.FillAsync("Owned by the team");
        await _page.ClickAsync("button:has-text('Save Overview')");
        await Assertions.Expect(_page.Locator(".inline-status")).ToContainTextAsync("Project overview saved.");

        var repository = new RepositoryPageObject(_page, BaseUrl);
        await repository.NavigateAsync(templateId);
        await repository.SetSteeringContentAsync("Team steering");
        await repository.SaveBehaviourAsync();
        Assert.Contains("Behaviour saved", await repository.GetBehaviourSuccessMessageAsync());

        var project = await _fixture.ConfigStore.GetProjectByIdAsync(E2ETestSignIn.TeamProjectId, CancellationToken.None);
        Assert.Equal("Owned by the team", project!.Description);
        var template = (await _fixture.ConfigStore.LoadTemplatesForProjectAsync(E2ETestSignIn.TeamProjectId, CancellationToken.None))
            .Single(t => t.Id == templateId);
        Assert.Equal("Team steering", template.SteeringContent);
    }

    [Fact]
    public async Task NoAccessUser_SeesItsGroupsOnTheProfile()
    {
        await _page.GotoAsync(E2ETestSignIn.SignInUrl(BaseUrl, "carol", "unbound-group"));

        await _page.WaitForURLAsync(url => url.EndsWith("/user"));
        await Assertions.Expect(_page.Locator("[data-testid=profile-groups]")).ToContainTextAsync("unbound-group");

        await _page.GotoAsync($"{BaseUrl}/overview");
        await Assertions.Expect(_page.Locator("[data-testid=access-denied]")).ToContainTextAsync("You have no access yet");
    }

    /// <summary>Seeds one pending work item of the "Default" project into the database.</summary>
    private async Task<Guid> SeedPendingItemAsync(string issueIdentifier)
    {
        var id = Guid.NewGuid();
        await using var db = _fixture.DbContextFactory.CreateDbContext();
        db.WorkItems.Add(new CodingAgent.Infrastructure.Persistence.Entities.WorkItemEntity
        {
            Id = id,
            TaskType = WorkItemTaskType.Implementation,
            IssueIdentifier = issueIdentifier,
            IssueProviderConfigId = "issue-e2e",
            Status = WorkItemStatus.Pending,
            Payload = "{}",
            AgentSelector = "kiro,dotnet",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            TimeoutSeconds = 3600,
            ProjectId = Guid.Parse(WellKnownIds.DefaultProjectId),
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// Spec 052 Req 3.3, 9.5: when the session is gone (here: the cookie deleted, as after a logout in
    /// another browser), the next call through the BFF gets 401, the client confirms with the session
    /// endpoint and does a full navigation to the login page, with the page it was on as the return URL.
    /// </summary>
    [Fact]
    public async Task DeletedSession_LeadsToTheLoginPage_OnTheNextCall()
    {
        await _page.GotoAsync(E2ETestSignIn.SignInUrl(BaseUrl, E2ETestSignIn.ReaderUser));
        await _page.GotoCockpitPageAsync($"{BaseUrl}/overview");

        await _context!.ClearCookiesAsync();
        await _page.Locator("a.cockpit-nav-link[href='runs']").First.ClickAsync();

        await _page.WaitForURLAsync(LoginRedirect(), new() { Timeout = 15_000 });
        Assert.Contains("returnUrl=%2Fruns", _page.Url);
    }


    /// <summary>
    /// Spec 054 req 12.5 / DD13: a project-scoped user sees the brain review aggregate counts
    /// but NOT the individual lines, checks, or commit details on the run page.
    /// </summary>
    [Fact]
    public async Task BrainReview_SummaryHiddenFromProjectScopedUser()
    {
        // Seed a brain consolidation run for the team project with a v2 outcome
        var runId = Guid.NewGuid().ToString();
        await _fixture.HistoryService.AddRunSummaryAsync(new PipelineRunSummary
        {
            RunId = runId,
            IssueIdentifier = new IssueIdentifier("BrainConsolidation:global"),
            IssueTitle = "Brain Consolidation",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.BrainConsolidation,
            ProjectId = E2ETestSignIn.TeamProjectId,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            BrainConsolidationOutcome = new BrainConsolidationOutcome
            {
                Promoted = 2,
                Appended = 1,
                Retired = 0,
                MissedAgain = 0,
                Lines = [new BrainReviewLine { Action = "promoted", Scope = "general", File = "general/SKILL.md", Text = "a sensitive lesson" }],
                PushedCommitSha = "abc123def",
            }
        });

        // Sign in as alice (project-scoped reader) and navigate to the run page
        await _page.GotoAsync(E2ETestSignIn.SignInUrl(BaseUrl, "alice", E2ETestSignIn.TeamGroup));
        await _page.GotoAsync($"{BaseUrl}/runs/{runId}");
        await _page.WaitForSelectorAsync("[data-initialized='true']", new() { Timeout = 30_000 });

        // The aggregate counts (brain-review-counts) must be visible for a project reader
        await Assertions.Expect(_page.Locator("[data-testid='brain-review-counts']"))
            .ToBeVisibleAsync(new() { Timeout = 10_000 });

        // The individual review lines (brain-review-lines) must be absent for a project reader
        // (redacted by BrainReviewVisibility — spec 054 DD13, req 12.5)
        await Assertions.Expect(_page.Locator("[data-testid='brain-review-lines']"))
            .ToHaveCountAsync(0, new() { Timeout = 5_000 });
    }

    [GeneratedRegex(@"/login\?returnUrl=")]
    private static partial Regex LoginRedirect();
}
