using CodingAgent.Kubernetes;
using k8s;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace CodingAgent.Web.E2ETests.Infrastructure;

/// <summary>
/// Shared configuration for the E2E web application factories.
/// </summary>
internal static class E2ETestDefaults
{
    /// <summary>
    /// Base URL handed to the monolith for <c>PipelineApi:BaseUrl</c> when the harness runs the
    /// Blazor app on its own.
    ///
    /// Spec 045 made the monolith fast-fail at startup when this is unset. Where no API host is
    /// started, every config, run-history and provider store is replaced by an in-memory fake and
    /// no request leaves the process. The address is deliberately unroutable so a code path that
    /// *does* try to reach the API fails rather than silently talking to something real.
    /// </summary>
    public const string UnreachableApiBaseUrl = "http://127.0.0.1:1";

    /// <summary>
    /// The user-token signing key (spec 051) shared by the web and API hosts of the harness. The
    /// API refuses to start without one.
    /// </summary>
    public const string UserTokenSigningKey = "e2e-user-token-signing-key-0123456789abcdef";

    /// <summary>The web host's Data Protection key (spec 051 D10). The web host refuses to start without one.</summary>
    public const string DataProtectionKey = "e2e-data-protection-key-0123456789abcdef";

    /// <summary>
    /// Applies the database settings both hosts need at startup.
    ///
    /// Spec 041 made PostgreSQL mandatory and Spec 045 left <c>AddPooledDbContextFactory</c> in
    /// the monolith for <c>KubernetesWorkDistributor</c> / <c>KubernetesJobCleanup</c>, so
    /// <c>AddWorkDistribution</c> throws "Database__Host is not configured" before the host is
    /// built. No connection is opened: <see cref="E2EInMemoryDatabase"/> swaps the provider and
    /// <c>Database__SkipStartupInit</c> suppresses the startup probe and migrations.
    /// </summary>
    public static void ApplyDatabaseEnvironment()
    {
        Environment.SetEnvironmentVariable("Database__Host", "localhost");
        Environment.SetEnvironmentVariable("Database__Port", "5432");
        Environment.SetEnvironmentVariable("Database__Username", "test");
        Environment.SetEnvironmentVariable("Database__Password", "test");
        Environment.SetEnvironmentVariable("Database__Name", "test_db");
        Environment.SetEnvironmentVariable("Database__SslMode", "Disable");
        Environment.SetEnvironmentVariable("Database__SkipStartupInit", "true");
    }

    /// <summary>
    /// Turns off the wait between "not ready" and shutdown. It gives Kubernetes time to take the pod out of the Service;
    /// here it only made every host stop take 15 s, half a minute for a fixture with two hosts.
    /// </summary>
    public static void DisableReadinessDrain() => Environment.SetEnvironmentVariable("READINESS_DRAIN_DELAY_SECONDS", "0");

    /// <summary>
    /// Applies the pod-dispatch settings <c>DispatchServiceOptionsFactory</c> reads.
    ///
    /// These are supplied as configuration rather than by hand-registering
    /// <c>ChatJobDispatcher</c> with a literal options object, so the harness exercises the same
    /// factory and the same <c>ValidateAndClamp</c> pass the real process does. The credential
    /// pool is the load-bearing one: chat dispatch claims a PVC from it and an empty pool means
    /// no pod is ever created.
    /// </summary>
    public static void ApplyDispatchEnvironment()
    {
        Environment.SetEnvironmentVariable("WorkDistribution__Namespace", "test");
        Environment.SetEnvironmentVariable("WorkDistribution__OrchestratorUrl", "http://test-orchestrator");
        Environment.SetEnvironmentVariable("WorkDistribution__AgentApiKeySecretName", "agent-api-key");
        Environment.SetEnvironmentVariable("WorkDistribution__AgentServiceAccountName", "agent-sa");
        Environment.SetEnvironmentVariable("WorkDistribution__CredentialPools__Kiro__0", "fake-pvc-0");
        Environment.SetEnvironmentVariable("WorkDistribution__CredentialPools__Kiro__1", "fake-pvc-1");
        Environment.SetEnvironmentVariable("WorkDistribution__Dispatch__ChatJobMaxDurationSeconds", "7200");
        // 30s, matching the production default. The original 10s was meant to fail fast for broken
        // dispatches — but loaded CI runners can take 12s+ for a real Kestrel+WebSocket+SignalR
        // handshake on the second concurrent chat connection, which caused false failures.
        // The poll interval in ChatJobDispatcher was simultaneously reduced from 2s to 500ms, so a
        // working dispatch still finds the agent within one poll after it registers (~500ms) rather
        // than up to 2s. Net effect: broken dispatches fail within 30s instead of 10s (still well
        // within the 15-minute CI budget at 10 chat tests), and timing-sensitive connections never
        // time out.
        Environment.SetEnvironmentVariable("WorkDistribution__Dispatch__ChatPodConnectTimeoutSeconds", "30");
        Environment.SetEnvironmentVariable("WorkDistribution__Dispatch__ChatTerminationGracePeriodSeconds", "10");
        Environment.SetEnvironmentVariable("WorkDistribution__Dispatch__ChatIdleTimeoutSeconds", "90");
    }

    /// <summary>
    /// Clears the settings applied above on teardown so a factory cannot leak configuration into
    /// the next fixture in the same test process.
    /// </summary>
    public static void ClearDatabaseEnvironment()
    {
        foreach (var key in new[]
                 {
                     "Database__Host", "Database__Port", "Database__Username", "Database__Password",
                     "Database__Name", "Database__SslMode",
                     "Database__SkipStartupInit", "READINESS_DRAIN_DELAY_SECONDS", "AGENT_API_KEY",
                     "PipelineApi__BaseUrl", "PipelineApi__HubUrl", "PipelineLoop__ConfigCacheTtlSeconds",
                     "WorkDistribution__Namespace", "WorkDistribution__OrchestratorUrl",
                     "WorkDistribution__AgentApiKeySecretName", "WorkDistribution__AgentServiceAccountName",
                     "WorkDistribution__CredentialPools__Kiro__0", "WorkDistribution__CredentialPools__Kiro__1",
                     "WorkDistribution__Dispatch__ChatJobMaxDurationSeconds",
                     "WorkDistribution__Dispatch__ChatPodConnectTimeoutSeconds",
                     "WorkDistribution__Dispatch__ChatTerminationGracePeriodSeconds",
                     "WorkDistribution__Dispatch__ChatIdleTimeoutSeconds"
                 })
        {
            Environment.SetEnvironmentVariable(key, null);
        }
    }

    /// <summary>
    /// Installs the job templates both hosts dispatch against.
    ///
    /// <para>
    /// <c>JobTemplateStore</c> loads <c>/app/config/job-templates.yaml</c>, which exists only
    /// in-cluster where the ConfigMap is mounted, so every host in the harness has to be given a
    /// literal set instead. Both hosts are given the <em>same</em> set from here rather than each
    /// declaring its own: the API dispatches chat pods and the monolith owns work-item cleanup, and
    /// when the two lists drifted apart a chat test asking for a selector only one side knew about
    /// failed with "no template for selector" — a harness artifact that looks exactly like a
    /// product bug.
    /// </para>
    ///
    /// <para>
    /// <c>maxConcurrent</c> is high enough to stay out of the way; a test asserting on concurrency
    /// limits sets its own.
    /// </para>
    /// </summary>
    public static void InstallJobTemplates(IServiceCollection services)
    {
        services.RemoveAll<JobTemplateStore>();
        services.AddSingleton(JobTemplateStore.LoadFromYaml("""
            - labels: "kiro,dotnet"
              image: "chemsorly/coding-agent:kiro-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "kiro"
              maxConcurrent: 5
            - labels: "kiro,python"
              image: "chemsorly/coding-agent:kiro-python-latest"
              imagePullPolicy: "Always"
              providerType: "kiro"
              maxConcurrent: 5
            - labels: "kiro,node"
              image: "chemsorly/coding-agent:kiro-node-latest"
              imagePullPolicy: "Always"
              providerType: "kiro"
              maxConcurrent: 5
            - labels: "opencode,dotnet"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "claude,dotnet"
              image: "chemsorly/coding-agent:claude-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "claude"
              maxConcurrent: 5
            # ── Test-only selectors ─────────────────────────────────────────────────
            # Dispatching a Pending work item (POST /api/work-items/{id}/dispatch) needs a matching
            # JobTemplate, or the item is deferred with "no_template".
            # Each test class that seeds its own AgentProfile puts it on a job template of its own
            # (e.g. "db-e2e", "edge-e2e") to isolate its dispatches from other parallel tests. Since spec 053 a claim
            # is refused when the profile's job template is missing or has no providerType.
            # These labels don't correspond to real images; providerType "opencode" is used so
            # no PVC availability check fires (only kiro agents require a PVC).
            # The empty-labels entry covers consolidation dispatches where no required labels
            # are configured (AgentSelectorKey.From([]) == "").
            - labels: ""
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "conflict-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "db-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "edge-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "integrity-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "race-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "special-label"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "unhappy-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "ui-test"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "backend"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "busy-test"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "disabled-test"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "dotnet-special"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "fifo-sel"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "frontend"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "jc-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "jc-limit-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 1
            - labels: "issue-ops"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "setup-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "staleness-s1"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "staleness-s2"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "staleness-s3"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "staleness-s4"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "staleness-s5"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "triage-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            - labels: "triage-attention-e2e"
              image: "chemsorly/coding-agent:opencode-dotnet10-latest"
              imagePullPolicy: "Always"
              providerType: "opencode"
              maxConcurrent: 5
            """));
    }

    /// <summary>
    /// Replaces the real Kubernetes client with a stub.
    ///
    /// <c>RegisterConsolidationServices</c> builds a <c>k8s.Kubernetes</c> from in-cluster config
    /// or <c>~/.kube/config</c> and throws "No usable Kubernetes configuration" when neither
    /// resolves. <c>LeaderElectionService</c> is a hosted service that takes it, so the monolith
    /// resolves it during startup and the whole harness dies wherever no kubeconfig exists —
    /// which is every CI container, and is why this only shows up outside a developer machine
    /// with Docker Desktop installed.
    /// </summary>
    public static void InstallKubernetesStub(IServiceCollection services)
    {
        services.RemoveAll<IKubernetes>();
        services.AddSingleton(new Mock<IKubernetes>().Object);
    }

    /// <summary>
    /// Gives each host build a fresh Serilog global logger.
    ///
    /// <c>UseSerilog</c> captures <c>Log.Logger</c> during host build and freezes it when it is a
    /// reloadable logger. The harness builds two hosts in one process, so leaving the first
    /// host's frozen logger in place makes the second build throw. Assigning a plain logger here
    /// hands each build something it can take ownership of.
    /// </summary>
    public static void ResetSerilogBootstrapLogger()
    {
        Serilog.Log.Logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Warning()
            .CreateLogger();
    }
}
