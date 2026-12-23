using System.Runtime.CompilerServices;
using CodingAgent.Infrastructure.Resilience;

namespace CodingAgent.Infrastructure.UnitTests;

/// <summary>
/// Assembly-wide test setup: shrinks the resilience pipelines' base retry backoff to ~0 so tests that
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

        // The FsCheck properties and the GitLab mock block their threads on async work. The pool starts with one thread per
        // core and adds about one a second, so on a 4-core runner every test stood still for 10 s and more.
        ThreadPool.GetMinThreads(out var workers, out var io);
        ThreadPool.SetMinThreads(Math.Max(workers, 64), io);
    }
}
