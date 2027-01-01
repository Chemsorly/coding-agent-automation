using System.Runtime.CompilerServices;
using Bunit;
using CodingAgent.Infrastructure.Resilience;

namespace CodingAgent.Web.UnitTests;

/// <summary>
/// Assembly-wide test setup. It shrinks the resilience pipelines' base retry backoff to ~0 so tests that
/// exercise retry BEHAVIOUR (retry counts, exception mapping, exhaustion) don't wait real exponential
/// backoff (1–5 s per retry). No test asserts wall-clock backoff duration, so this is behaviour-preserving.
/// Runs once when the test assembly loads, before any test — never mutated afterwards, so it is safe for
/// xUnit's parallel test collections.
/// </summary>
internal static class TestResilienceSetup
{
    [ModuleInitializer]
    internal static void Init()
    {
        ResiliencePipelineFactory.TestRetryDelayOverride = TimeSpan.FromMilliseconds(1);

        // Component tests block their thread in Render and WaitFor…, while the renders they wait for need a pool thread. The
        // pool starts with one thread per core and adds about one a second, so on a 4-core runner a render could come after
        // bUnit's default limit of 1 s ("Check count: 0"). The limit only ends a test that hangs: a wait returns as soon as it holds.
        ThreadPool.GetMinThreads(out var workers, out var io);
        ThreadPool.SetMinThreads(Math.Max(workers, 64), io);
        BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(30);
    }
}
