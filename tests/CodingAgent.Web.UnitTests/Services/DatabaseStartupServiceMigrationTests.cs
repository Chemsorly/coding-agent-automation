using AwesomeAssertions;
using CodingAgent.Infrastructure;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Services;

/// <summary>
/// <see cref="DatabaseStartupService.HandleMigrationsAsync"/> on the Npgsql provider with a faked migration history
/// and migrator, so no database is needed. BaselineMigrationTests covers the same method on a real Postgres.
/// </summary>
public sealed class DatabaseStartupServiceMigrationTests : IDisposable
{
    private readonly Mock<IHistoryRepository> _history = new();
    private readonly Mock<IMigrator> _migrator = new();
    private readonly Mock<IDistributedLockProvider> _locks = new();
    private readonly ServiceProvider _efServices;
    private readonly DbContextOptions<PipelineDbContext> _options;
    private bool _lockHeld;

    public DatabaseStartupServiceMigrationTests()
    {
        _efServices = new ServiceCollection()
            .AddEntityFrameworkNpgsql()
            .AddScoped(_ => _history.Object)
            .AddScoped(_ => _migrator.Object)
            .BuildServiceProvider();
        _options = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseNpgsql("Host=unused")
            .UseInternalServiceProvider(_efServices)
            .Options;
        var lockHandle = new Mock<IAsyncDisposable>();
        lockHandle.Setup(h => h.DisposeAsync()).Callback(() => _lockHeld = false).Returns(ValueTask.CompletedTask);
        _locks.Setup(l => l.AcquireAsync(DatabaseStartupService.MigrationLockKey, It.IsAny<CancellationToken>()))
            .Callback(() => _lockHeld = true)
            .ReturnsAsync(lockHandle.Object);
    }

    public void Dispose() => _efServices.Dispose();

    [Fact]
    public async Task WhenMigrationsArePending_ShouldApplyThemUnderTheMigrationLock()
    {
        SetApplied();
        bool? lockHeldWhileMigrating = null;
        _migrator.Setup(m => m.MigrateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => lockHeldWhileMigrating = _lockHeld)
            .Returns(Task.CompletedTask);

        await CreateService().HandleMigrationsAsync(CancellationToken.None);

        VerifyMigrated(Times.Once());
        lockHeldWhileMigrating.Should().BeTrue("another API replica can start at the same time");
    }

    [Fact]
    public async Task WhenNothingIsPending_ShouldNotMigrate()
    {
        using var db = new PipelineDbContext(_options);
        SetApplied([.. db.Database.GetMigrations()]);

        await CreateService().HandleMigrationsAsync(CancellationToken.None);

        VerifyMigrated(Times.Never());
    }

    [Fact]
    public async Task WhenTheDatabaseStoppedBeforeTheBaseline_ShouldFailWithoutMigrating()
    {
        SetApplied("20260626190950_InitialCreate");

        var act = () => CreateService().HandleMigrationsAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Deploy a build from before the squash*");
        VerifyMigrated(Times.Never());
    }

    private void SetApplied(params string[] migrationIds) =>
        _history.Setup(h => h.GetAppliedMigrationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. migrationIds.Select(id => new HistoryRow(id, "11.0.0"))]);

    private void VerifyMigrated(Times times) =>
        _migrator.Verify(m => m.MigrateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), times);

    private DatabaseStartupService CreateService()
    {
        var factory = new Mock<IDbContextFactory<PipelineDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new PipelineDbContext(_options));
        return new DatabaseStartupService(factory.Object, _locks.Object, Serilog.Core.Logger.None);
    }
}
