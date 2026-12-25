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
}
