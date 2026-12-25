using CodingAgent.Api.Dispatch;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Web.TestUtilities;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>The connection check of the work item store for tests that are not about it.</summary>
internal static class TestJobConnectionChecks
{
    /// <summary>Lets every job pass: nothing is stored that it could refuse.</summary>
    public static JobConnectionCheck AllowsAll()
    {
        var config = new InMemoryConfigurationStore();
        return new JobConnectionCheck(config, config, new ConnectionLog(Serilog.Core.Logger.None));
    }

    /// <summary>A connection lock that nobody else holds, or the one of <paramref name="locks"/> with a short wait.</summary>
    public static ConnectionLock FreeLock(IDistributedLockProvider? locks = null) =>
        new(locks ?? new InProcessDistributedLockProvider(), TimeProvider.System, locks is null ? null : TimeSpan.FromMilliseconds(50));
}
