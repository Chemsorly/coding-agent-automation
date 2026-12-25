using System.Security.Claims;
using AwesomeAssertions;
using CodingAgent.Api;
using CodingAgent.Api.Connections;
using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Infrastructure.Persistence.Stores;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Http;
using Serilog.Core;

namespace CodingAgent.Infrastructure.IntegrationTests.Persistence;

/// <summary>
/// Spec 062 10.1, "Races": two API replicas on one PostgreSQL. One gives connections to a project while the other lets a
/// repository of another project use one of them. Whichever comes second is refused, so no repository is left on a
/// connection it may not use. The route takes the lock through a filter, which a test without an HTTP host stands for with
/// <see cref="ConnectionLock.RunAsync{T}"/>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConnectionLockRaceTests(WorkItemPostgresFixture fixture) : IClassFixture<WorkItemPostgresFixture>
{
    private const int Rounds = 4;

    private sealed record Replica(PostgresConfigurationStore Store, ConnectionStore Connections, ConnectionLock Lock, OpenWorkReader OpenWork)
    {
        private static readonly ConnectionLog Log = new(Logger.None);

        public Task<IResult> GiveToAsync(string project, params ProviderConfig[] connections) => Lock.RunAsync(
            () => UiProviderEndpoints.SetOwner(new UiConnectionOwnerRequest(connections.Select(c => c.Id).ToList(), project), Store, Connections,
                OpenWork, User(new AccessGrant(AccessRole.Admin, new Dictionary<string, AccessRole>(), [])), Log, default), default);

        public Task<IResult> UseBrainAsync(string project, PipelineJobTemplate template, ProviderConfig brain) => Lock.RunAsync(
            () => new ProjectBindingService(Store, new TemplateSaveServices(Store, JobTemplateStore.CreateEmpty(), null!), Log).SaveBindingAsync(
                project, template.Id, new UiRepositoryBinding(brain.Id, false, null, null, true),
                User(new AccessGrant(AccessRole.None, new Dictionary<string, AccessRole> { [project] = AccessRole.Admin }, [])), default), default);

        private static UserAccess User(AccessGrant grant) => UserAccess.For(new ClaimsPrincipal(new ClaimsIdentity(AccessGrantClaims.ToClaims(grant), "test")));
    }

    private Replica NewReplica()
    {
        var (factory, locks) = fixture.CreateReplica();
        return new Replica(new PostgresConfigurationStore(factory, TimeSpan.Zero), new ConnectionStore(factory),
            new ConnectionLock(locks, TimeProvider.System), new OpenWorkReader(factory));
    }

    private static ProviderConfig Connection(ProviderKind kind, RepositoryRole role = RepositoryRole.Work) => new()
    {
        Id = Guid.NewGuid().ToString(), Kind = kind, ProviderType = ProviderTypes.GitLab, DisplayName = $"{kind} {role}", RepositoryRole = role,
        Settings = new Dictionary<string, string> { ["projectId"] = Random.Shared.Next().ToString() }
    };

    [Fact]
    public async Task AnOwnerChangeAndABindingAtTheSameTime_LeaveNoRepositoryOnAForeignConnection()
    {
        if (fixture.IsDockerUnavailable) return;
        fixture.InitializationException.Should().BeNull("the container must start and all migrations must apply");
        var (one, two) = (NewReplica(), NewReplica());

        for (var round = 1; round <= Rounds; round++)
        {
            var (shop, payments) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
            await one.Store.SaveProjectAsync(new PipelineProject { Id = shop, Name = $"Shop {round}" }, default);
            await one.Store.SaveProjectAsync(new PipelineProject { Id = payments, Name = $"Payments {round}" }, default);
            var (repo, issues) = (Connection(ProviderKind.Repository).WithOwner(shop), Connection(ProviderKind.Issue).WithOwner(shop));
            var (brain, second) = (Connection(ProviderKind.Repository, RepositoryRole.Brain), Connection(ProviderKind.Repository, RepositoryRole.Brain));
            var template = new PipelineJobTemplate { Id = Guid.NewGuid().ToString(), Name = "Api", RepoProviderId = repo.Id, IssueProviderId = issues.Id };
            await one.Connections.AddAsync([repo, issues, brain, second], template, shop, default);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<int> AtOnce(Func<Task<IResult>> change)
            {
                await start.Task;
                return ((IStatusCodeHttpResult)await change()).StatusCode!.Value;
            }
            var given = Task.Run(() => AtOnce(() => one.GiveToAsync(payments, second, brain)));
            var used = Task.Run(() => AtOnce(() => two.UseBrainAsync(shop, template, brain)));
            start.SetResult();
            var answers = await Task.WhenAll(given, used);

            answers.Should().BeEquivalentTo([StatusCodes.Status200OK, StatusCodes.Status400BadRequest], $"round {round}: exactly one of them is refused");
            var brainOwner = (await one.Store.GetProviderConfigByIdAsync(brain.Id, ProviderKind.Repository, default))!.OwnerProjectId;
            var secondOwner = (await one.Store.GetProviderConfigByIdAsync(second.Id, ProviderKind.Repository, default))!.OwnerProjectId;
            var usedBrain = (await one.Store.LoadTemplatesForProjectAsync(shop, default)).Single().BrainProviderId;
            (brainOwner, secondOwner, usedBrain).Should().Be(
                answers[0] == StatusCodes.Status200OK ? (payments, payments, (string?)null) : (null, null, brain.Id), $"round {round}");
        }
    }
}
