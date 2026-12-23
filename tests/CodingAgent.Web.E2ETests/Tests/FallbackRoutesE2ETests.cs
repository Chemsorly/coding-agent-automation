using System.Text.Json;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.E2ETests.Infrastructure;
using CodingAgent.Web.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// Spec 061 req 3.1, 4.5, 11.4: a work item whose main route's credential is paused runs on its row's fallback, and a
/// run refused part-way on a job template the fallback does not share is queued again and lands on the fallback.
/// Main: Claude subscription on claude,dotnet. Fallback: OpenCode on opencode,dotnet (another image, so no in-run
/// switch). ResetAll clears the routing table and the pauses before and after every test.
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2ECollection.Name)]
public sealed class FallbackRoutesE2ETests : HeadlessE2ETestBase
{
    private const string IssueId = "6101";
    private const string MainProfileId = "profile-fallback-main";
    private const string FallbackProfileId = "profile-fallback-opencode";
    private const string MainAgentId = "fallback-e2e-claude";
    private const string FallbackAgentId = "fallback-e2e-opencode";
    private const string FallbackModel = "e2efb/test-model";
    private const string FallbackBackendCredential = "opencode:e2efb";

    public FallbackRoutesE2ETests(E2EFixture fixture) : base(fixture) { }

    private CredentialPauseStore Pauses => Fixture.ApiServices.GetRequiredService<CredentialPauseStore>();

    private async Task SeedAsync()
    {
        Fixture.IssueProvider.Issues.Add(new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = IssueId,
            Title = "Fallback route",
            Description = "## Requirements\nDo the thing\n\n## Acceptance Criteria\n- [ ] Done",
            Labels = ["agent:next"],
        });
        await Fixture.ConfigStore.SaveTemplateAsync(WellKnownIds.DefaultProjectId, new PipelineJobTemplate
        {
            Id = "template-fallback-e2e",
            Name = "Fallback Template",
            IssueProviderId = "issue-e2e",
            RepoProviderId = "repo-e2e",
            Enabled = true,
        }, CancellationToken.None);
        await Fixture.ConfigStore.SaveAgentProfileAsync(E2ERouting.Converted(AgentRoutingTestData.Profile(
            MainProfileId, "claude,dotnet", "Fallback main Claude",
            new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.Subscription })),
            CancellationToken.None);
        await Fixture.ConfigStore.SaveAgentProfileAsync(E2ERouting.Converted(AgentRoutingTestData.Profile(
            FallbackProfileId, "opencode,dotnet", "Fallback OpenCode")), CancellationToken.None);
        await Fixture.SeedRoutingAsync(new AgentRouting
        {
            Default = new AgentRoute(MainProfileId, E2ERouting.Model, "auto",
                Fallback: new AgentRoute(FallbackProfileId, FallbackModel, "auto")),
            FallbackEnabled = true,
        });
    }

    private Task PauseByHandAsync(string credential) => Pauses.PauseAsync(
        new AgentCredentialPause(credential, CredentialPauseReasons.Manual, CredentialPauseSources.Manual,
            DateTimeOffset.UtcNow, null, "e2e", PausedBy: "e2e"),
        CancellationToken.None);

    private static AgentRouteSnapshot RouteOf(WorkItemEntity item) =>
        JsonSerializer.Deserialize<JobDistributionRequest>(item.Payload!, PipelineJsonOptions.Lenient)!.Route!;

    private async Task<WorkItemEntity?> ItemAsync(Guid id)
    {
        await using var db = Fixture.DbContextFactory.CreateDbContext();
        return await db.WorkItems.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id);
    }

    private async Task<WorkItemEntity?> RequeuedAsync(Guid endedId)
    {
        await using var db = Fixture.DbContextFactory.CreateDbContext();
        return await db.WorkItems.AsNoTracking()
            .Where(w => w.IssueIdentifier == IssueId && w.Id != endedId)
            .OrderByDescending(w => w.CreatedAt)
            .FirstOrDefaultAsync();
    }

    private static async Task<T> EventuallyAsync<T>(Func<Task<T?>> read, Func<T, bool> done, TimeSpan timeout, string what)
        where T : class
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        T? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            last = await read();
            if (last is not null && done(last))
                return last;
            await Task.Delay(200);
        }
        throw new TimeoutException($"{what} did not happen within {timeout.TotalSeconds}s (last: {last})");
    }

    [Fact]
    public async Task Dispatch_MainPaused_RoutesToFallbackTemplate_Spec061Req3_1()
    {
        try
        {
            await SeedAsync();
            await PauseByHandAsync(AgentCredentials.ClaudeSubscription);
            await using var agent = new FakeAgentClient(FallbackAgentId, "opencode", "dotnet");
            await agent.ConnectAsync(AgentHubUrl, Fixture.ApiKey);

            var result = await DispatchIssueAsync(IssueId);
            Assert.True(result.Success, $"Dispatch failed: {result.ErrorMessage}");
            var assignment = await agent.JobAssigned.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(FallbackProfileId, assignment.AgentProviderConfigId);

            var item = await ItemAsync(Guid.Parse(result.WorkItemId!));
            Assert.NotNull(item);
            Assert.Equal(FallbackBackendCredential, item.Credential);
            Assert.Equal(AgentCredentials.ClaudeSubscription, item.FallbackCredential);
            Assert.Equal("dotnet,opencode", item.AgentSelector);
            Assert.Null(item.HoldReason);
            var route = RouteOf(item);
            Assert.True(route.IsFallback);
            Assert.Equal(FallbackProfileId, route.ProfileId);
            Assert.Equal(FallbackModel, route.Model);
            Assert.Equal(CredentialPauseReasons.Manual, route.FallbackReason);
        }
        finally
        {
            await Fixture.ResetAllAsync();
        }
    }

    [Fact]
    public async Task Dispatch_BothPaused_WaitsWithBothPauses_AndResumeRoutesToMain_Spec061Req3_2()
    {
        try
        {
            await SeedAsync();
            await PauseByHandAsync(AgentCredentials.ClaudeSubscription);
            await PauseByHandAsync(FallbackBackendCredential);
            await using var main = new FakeAgentClient(MainAgentId, "claude", "dotnet");
            await main.ConnectAsync(AgentHubUrl, Fixture.ApiKey);
            await using var fallback = new FakeAgentClient(FallbackAgentId, "opencode", "dotnet");
            await fallback.ConnectAsync(AgentHubUrl, Fixture.ApiKey);

            var result = await DispatchIssueAsync(IssueId);
            Assert.True(result.Success, $"Dispatch failed: {result.ErrorMessage}");
            var id = Guid.Parse(result.WorkItemId!);

            // The dispatch loop writes the hold, not DispatchIssueAsync.
            var held = await EventuallyAsync(() => ItemAsync(id), w => w.HoldReason is not null,
                TimeSpan.FromSeconds(10), "The item's hold");
            Assert.Equal(WorkItemStatus.Pending, held.Status);
            Assert.Equal(HoldReasons.CredentialPaused, held.HoldReason);
            Assert.Equal(AgentCredentials.ClaudeSubscription, held.Credential);
            Assert.Equal(FallbackBackendCredential, held.FallbackCredential);
            Assert.Contains("Claude subscription paused", held.HoldText);
            Assert.Contains("; fallback OpenCode · e2efb paused", held.HoldText);

            await Fixture.JobController.DispatchOnceAsync();
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.False(main.JobAssigned.Task.IsCompleted);
            Assert.False(fallback.JobAssigned.Task.IsCompleted);

            await Pauses.ResumeAsync(AgentCredentials.ClaudeSubscription, "e2e", CancellationToken.None);
            await Fixture.JobController.DispatchOnceAsync();

            var started = await EventuallyAsync(() => ItemAsync(id), w => w.AssignedAgentId is not null,
                TimeSpan.FromSeconds(15), "The item's dispatch after the resume");
            Assert.Equal(MainAgentId, started.AssignedAgentId);
            Assert.Equal(AgentCredentials.ClaudeSubscription, started.Credential);
            Assert.False(RouteOf(started).IsFallback);
        }
        finally
        {
            await Fixture.ResetAllAsync();
        }
    }

    [Fact]
    public async Task Requeue_OtherImageFallback_NextDispatchUsesFallback_Spec061Req4_5()
    {
        try
        {
            await SeedAsync();
            await using var main = new FakeAgentClient(MainAgentId, "claude", "dotnet");
            await main.ConnectAsync(AgentHubUrl, Fixture.ApiKey);
            await using var fallback = new FakeAgentClient(FallbackAgentId, "opencode", "dotnet");
            await fallback.ConnectAsync(AgentHubUrl, Fixture.ApiKey);

            var result = await DispatchIssueAsync(IssueId);
            Assert.True(result.Success, $"Dispatch failed: {result.ErrorMessage}");
            var endedId = Guid.Parse(result.WorkItemId!);
            var assignment = await main.JobAssigned.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(MainProfileId, assignment.AgentProviderConfigId);

            // Act: the main agent's quota runs out; it reports a Failed completion carrying the provider failure.
            await main.AcceptAndCompleteJobWithPayloadAsync(assignment.JobId, new JobCompletionPayload
            {
                FinalStep = PipelineStep.Failed,
                FailureReason = "Claude usage limit reached",
                CompletedAt = DateTimeOffset.UtcNow,
                AnalysisConcerns = [],
                AnalysisBlockingIssues = [],
                BlacklistedFilesDetected = [],
                CodeReviewAgentsRun = [],
                ProviderFailure = AgentProviderFailure.Create(
                    AgentProviderFailure.QuotaExhausted, DateTimeOffset.UtcNow.AddHours(5), "Claude AI usage limit reached"),
            });

            var ended = await WaitForWorkItemStatusAsync(endedId, WorkItemStatus.Failed, TimeSpan.FromSeconds(15));
            Assert.Equal(FailureReason.ProviderUnavailable, ended.FailureReason);
            var pause = await Pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None);
            Assert.NotNull(pause);
            Assert.Equal(CredentialPauseReasons.QuotaExhausted, pause.Reason);

            // Assert: the next dispatch starts the requeued work on the fallback.
            await Fixture.JobController.DispatchOnceAsync();
            var requeued = await EventuallyAsync(() => RequeuedAsync(endedId), w => w.Status != WorkItemStatus.Pending,
                TimeSpan.FromSeconds(15), "The requeued item's dispatch");
            Assert.Equal(FallbackAgentId, requeued.AssignedAgentId);
            Assert.Null(requeued.HoldReason);
            Assert.Equal(FallbackBackendCredential, requeued.Credential);
            Assert.Equal(AgentCredentials.ClaudeSubscription, requeued.FallbackCredential);
            var route = RouteOf(requeued);
            Assert.True(route.IsFallback);
            Assert.Equal(CredentialPauseReasons.QuotaExhausted, route.FallbackReason);

            var requeuedAssignment = await fallback.JobAssigned.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(FallbackProfileId, requeuedAssignment.AgentProviderConfigId);
        }
        finally
        {
            await Fixture.ResetAllAsync();
        }
    }
}
