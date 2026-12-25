using CodingAgent.Api;
using CodingAgent.Api.Notifications;
using CodingAgent.Web.E2ETests.Fakes;
using CodingAgent.AgentGateway;
using CodingAgent.Infrastructure;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Orchestration.Redis;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;

namespace CodingAgent.Web.E2ETests.Infrastructure;

/// <summary>
/// Runs <c>CodingAgent.Api</c> on a real Kestrel port for the E2E harness.
///
/// From Spec 044 the API is the sole host of <c>/hubs/agent</c> and <c>/api/work-items/*</c> —
/// the monolith's <c>MapHub</c> is gone — so a fake agent that connects to the Blazor app gets a
/// 405 on negotiate. The harness therefore runs both processes, and this factory is the half the
/// agents talk to.
///
/// Both hosts live in the same test process, so shared state is passed in rather than
/// synchronised: the same EF InMemory database name, the same seeded
/// <see cref="InMemoryConfigurationStore"/>, and the same run-history fake the assertions read.
///
/// Targets <see cref="ApiHostMarker"/> rather than <c>Program</c>: both assemblies expose a
/// global <c>Program</c> and this project references both.
/// </summary>
public sealed class ApiE2EWebApplicationFactory : WebApplicationFactory<ApiHostMarker>
{
    private readonly string _dbName;
    private readonly InMemoryConfigurationStore _configStore;
    private readonly InMemoryPipelineRunHistoryService _historyService;
    private readonly FakeProviderFactory _fakeProviders;
    private readonly FakeKubernetesJobClient _fakeK8sClient;
    private readonly string _apiKey;

    /// <summary>
    /// When non-null, the factory replaces <see cref="IAgentRegistryService"/>,
    /// <see cref="IOrchestratorRunService"/>, and <see cref="AgentReservationService"/> with their
    /// distributed implementations backed by this shared store. Used by
    /// <see cref="MultiReplicaE2EFixture"/> to simulate two API replicas sharing Redis state.
    /// </summary>
    private readonly FakeRedisStore? _sharedRedisStore;

    /// <summary>When non-null, <see cref="E2ESettingsShim"/> answers the database-backed settings routes from it.</summary>
    private readonly InMemoryPipelineApiConfigClient? _uiSettings;

    public NotificationRequestLog NotificationLog { get; } = new();

    public ApiE2EWebApplicationFactory(
        string dbName,
        InMemoryConfigurationStore configStore,
        InMemoryPipelineRunHistoryService historyService,
        FakeProviderFactory fakeProviders,
        FakeKubernetesJobClient fakeK8sClient,
        string apiKey,
        FakeRedisStore? sharedRedisStore = null,
        InMemoryPipelineApiConfigClient? uiSettings = null)
    {
        _dbName = dbName;
        _configStore = configStore;
        _historyService = historyService;
        _fakeProviders = fakeProviders;
        _fakeK8sClient = fakeK8sClient;
        _apiKey = apiKey;
        _sharedRedisStore = sharedRedisStore;
        _uiSettings = uiSettings;

        // Spec 057: the API counts running agents from the Job list. A real Job ends when its pod exits; the fake's
        // Jobs never do, so report the Job of an ended work item as Complete (see FakeKubernetesJobClient).
        var db = E2EInMemoryDatabase.Factory(dbName);
        fakeK8sClient.IsWorkItemActive = id =>
        {
            using var ctx = db.CreateDbContext();
            return ctx.WorkItems.AsNoTracking().Any(w => w.Id == id
                && (w.Status == WorkItemStatus.Pending || w.Status == WorkItemStatus.Dispatched || w.Status == WorkItemStatus.Running));
        };

        UseKestrel(0);
    }

    /// <summary>Base address of the running API, e.g. <c>http://localhost:12345</c>.</summary>
    public string ServerAddress => ClientOptions.BaseAddress.ToString().TrimEnd('/');

    /// <summary>Agent registry — agents register here, not on the monolith.</summary>
    public AgentRegistryService AgentRegistry => Services.GetRequiredService<AgentRegistryService>();

    /// <summary>In-memory run state — owned by the API since the hub moved.</summary>
    public IOrchestratorRunService RunService => Services.GetRequiredService<IOrchestratorRunService>();

    /// <summary>
    /// Chat job dispatcher — moved to the API host (Spec 044/045 follow-up) so it polls the
    /// registry that the hub actually writes to.
    /// </summary>
    public ChatJobDispatcher ChatDispatcher => Services.GetRequiredService<ChatJobDispatcher>();

    /// <summary>
    /// Clears the per-test state this host owns.
    ///
    /// Both of these live here rather than in the monolith because Spec 044 moved the hub, and
    /// neither was being reset between tests: an agent connected by one test stayed Idle in the
    /// registry for every test that followed. That is not merely stale data — <see
    /// cref="FakeJobController"/> claims Pending work for any idle agent it finds, so a leftover
    /// agent silently consumed work items belonging to tests that meant to drive dispatch
    /// themselves, and those tests failed with "expected 1 job, got 0".
    /// </summary>
    public void ResetAll()
    {
        Services.GetRequiredService<AgentRegistryService>().Reset();
        Services.GetRequiredService<OrchestratorRunService>().Reset();
        NotificationLog.Clear();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        E2ETestDefaults.ApplyDatabaseEnvironment();
        E2ETestDefaults.DisableReadinessDrain();
        Environment.SetEnvironmentVariable("AGENT_API_KEY", _apiKey);
        Environment.SetEnvironmentVariable("UserToken__SigningKey", E2ETestDefaults.UserTokenSigningKey);

        // Chat dispatch reads its namespace, PVC credential pool and pod timeouts from
        // configuration through DispatchServiceOptionsFactory. The Blazor factory also applies
        // these, but this host is built first, so relying on that ordering would leave the API's
        // options at their defaults — an empty credential pool, which makes every kiro chat
        // dispatch fail to claim a PVC.
        E2ETestDefaults.ApplyDispatchEnvironment();

        E2ETestDefaults.ResetSerilogBootstrapLogger();

        builder.UseEnvironment("Development");

        builder.ConfigureServices(services =>
        {
            services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));

            // Background loops (dispatch, reconciliation, leader election, retention sweeps) would
            // race the assertions. The hub is not a hosted service, so it survives this.
            services.RemoveAll<IHostedService>();

            E2EInMemoryDatabase.Install(services, _dbName);

            services.RemoveAll<IDistributedLockProvider>();
            services.AddDistributedLockProvider(null);

            services.RemoveAll<IDatabaseProbe>();
            services.AddSingleton<IDatabaseProbe>(new NoOpDatabaseProbe());

            // Config comes from the same store the tests seed, so the API and the Blazor app agree
            // on templates, profiles and provider configs without a round-trip to Postgres.
            ReplaceSingleton<IConfigurationStore>(services, _configStore);
            ReplaceSingleton<IPipelineConfigStore>(services, _configStore);
            ReplaceSingleton<IProviderConfigStore>(services, _configStore);
            ReplaceSingleton<IConnectionStore>(services, _configStore);
            ReplaceSingleton<IAgentProfileStore>(services, _configStore);
            ReplaceSingleton<IQualityGateConfigStore>(services, _configStore);
            ReplaceSingleton<IReviewerConfigStore>(services, _configStore);
            ReplaceSingleton<IProjectStore>(services, _configStore);

            // Run history is asserted directly by the tests via the same instance.
            ReplaceSingleton<IPipelineRunHistoryService>(services, _historyService);

            // No real GitHub / Kiro CLI / Kubernetes in the harness.
            // Use the same FakeProviderFactory instance as the Blazor host so AgentHub's issue
            // operations (RequestCreateIssue, RequestCreateEpicIssue etc.) call through to the
            // in-memory fake rather than a null mock.CreateIssueProvider → NullReferenceException.
            ReplaceSingleton<IProviderFactory>(services, _fakeProviders);
            ReplaceSingleton(services, new Mock<IQualityGateValidator>().Object);

            // Spec 051 2.1c: Settings checks provider credentials here, and so do a project's connections (spec 062).
            // Every check passes, so forms save with dummy credentials without calling GitHub or GitLab.
            ReplaceSingleton<CodingAgent.Infrastructure.GitLab.GitLabValidationService>(services, new FakeGitLabValidationService());
            ReplaceSingleton<CodingAgent.Infrastructure.GitHub.GitHubValidationService>(services, new FakeGitHubValidationService());
            ReplaceSingleton<CodingAgent.Api.Connections.IConnectionChecker>(services, new FakeConnectionChecker());

            // The *same* fake cluster the Blazor host writes to. ChatJobDispatcher moved to this
            // host, so its Jobs land in whichever fake this registration names — and the tests
            // assert against the Blazor host's instance via Fixture.K8sClient. A second instance
            // here meant every chat Job was created into a fake nobody read, which reads as
            // "no Job was created" in every chat assertion.
            services.RemoveAll<IKubernetesJobClient>();
            services.AddSingleton<IKubernetesJobClient>(_fakeK8sClient);

            // Spec 052 V16: the settings routes whose handlers read the database answer from the
            // harness's configuration; the pages reach every other settings route for real.
            if (_uiSettings is not null)
                services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter>(new E2ESettingsShim(_uiSettings));
            E2ETestDefaults.InstallKubernetesStub(services);

            // Spec 043 moved JobTemplateStore into the API too.
            E2ETestDefaults.InstallJobTemplates(services);
            services.AddHttpClient(ApiNotificationServiceExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new RecordingNotificationHandler(NotificationLog));

            // ── Multi-replica: inject distributed services backed by FakeRedisStore ──
            // When a shared FakeRedisStore is provided (by MultiReplicaE2EFixture), replace the
            // in-memory service registrations with their distributed Redis-backed equivalents.
            // Both replica factories receive the *same* FakeRedisStore instance, so state written
            // by one replica is immediately visible to the other — simulating shared Redis.
            //
            // AddApiOrchestration registers IRedisStore? as a singleton resolved from
            // IConnectionMultiplexer, but we need both replica processes to share the *same*
            // FakeRedisStore instance rather than independently creating one from a multiplexer.
            // We therefore replace IAgentRegistryService and IOrchestratorRunService directly
            // with instances that already hold the shared store, rather than routing through IRedisStore.
            if (_sharedRedisStore is not null)
            {
                var store = _sharedRedisStore;

                // IAgentRegistryService → DistributedAgentRegistryService
                services.RemoveAll<IAgentRegistryService>();
                var distributedRegistry = new DistributedAgentRegistryService(store, Serilog.Log.Logger);
                services.AddSingleton<IAgentRegistryService>(distributedRegistry);

                // IOrchestratorRunService → DistributedRunService
                // IsIssueDistributedAsync: use a no-op delegate returning false
                // (no active work item) — correct for all multi-replica test scenarios.
                services.RemoveAll<IOrchestratorRunService>();
                services.AddSingleton<IOrchestratorRunService>(_ =>
                    new DistributedRunService(
                        store,
                        (_, _, _) => Task.FromResult(false),
                        Serilog.Log.Logger));
            }
        });
    }

    private static void ReplaceSingleton<T>(IServiceCollection services, T instance) where T : class
    {
        services.RemoveAll<T>();
        services.AddSingleton(instance);
    }

    private sealed class NoOpDatabaseProbe : IDatabaseProbe
    {
        public Task ProbeAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
