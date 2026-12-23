using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Web.E2ETests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>Headless tests of <see cref="E2EFixture.ResetAllAsync"/>, which every other E2E test starts with.</summary>
[Trait("Category", "E2E")]
[Collection(E2ECollection.Name)]
public sealed class E2EFixtureResetTests : HeadlessE2ETestBase
{
    // One pass of the fake job controller reads at most this many Pending items.
    private const int ItemsPerPass = 50;

    public E2EFixtureResetTests(E2EFixture fixture) : base(fixture) { }

    /// <summary>
    /// The previous test's dispatch pass may still be writing to its work items when a reset starts. A reset that does not wait
    /// for it mostly fails here with a DbUpdateConcurrencyException, but not always, hence the rounds.
    /// </summary>
    [Fact]
    public async Task ResetAllAsync_WhileADispatchPassWritesToWorkItems_LeavesTheTablesEmpty()
    {
        for (var round = 0; round < 5; round++)
        {
            await SeedEveryTableAsync(round);

            // An idle agent makes the controller route the Pending items, one write each. None is dispatched to it,
            // because no job template asks for its label.
            await using var agent = new FakeAgentClient($"reset-agent-{round}", "matches-no-template");
            await agent.ConnectAsync(AgentHubUrl, Fixture.ApiKey);
            await WaitUntilAsync(PassHasStartedWritingAsync, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1));

            await Fixture.ResetAllAsync();

            await using var db = Fixture.DbContextFactory.CreateDbContext();
            Assert.Empty(await db.WorkItems.AsNoTracking().ToListAsync());
            Assert.Empty(await db.PipelineRuns.AsNoTracking().ToListAsync());
            Assert.Empty(await db.KeyValueStore.AsNoTracking().ToListAsync());
            Assert.Empty(await db.Triages.AsNoTracking().ToListAsync());
        }
    }

    private async Task SeedEveryTableAsync(int round)
    {
        // Also seeds the routing table, a KeyValueStore row.
        for (var i = 0; i < ItemsPerPass; i++)
            await InsertPendingWorkItemAsync($"reset-{round}-{i}");

        await using var db = Fixture.DbContextFactory.CreateDbContext();
        db.PipelineRuns.Add(new PipelineRunEntity { RunId = Guid.NewGuid() });
        db.Triages.Add(new TriageEntity { Id = Guid.NewGuid() });
        await db.SaveChangesAsync();
        Assert.NotEmpty(await db.KeyValueStore.AsNoTracking().ToListAsync());
    }

    private async Task<bool> PassHasStartedWritingAsync()
    {
        await using var db = Fixture.DbContextFactory.CreateDbContext();
        return await db.WorkItems.AnyAsync(w => w.RowVersion > 0);
    }
}
