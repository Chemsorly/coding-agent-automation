using CodingAgent.Api;
using CodingAgent.Api.Dispatch;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Helpers;

/// <summary>
/// A <see cref="QueueLabelGuard"/> without trackers, for dispatch tests whose items were queued by hand
/// (<see cref="CodingAgent.Web.TestUtilities.WorkItemTestData.RoutablePayload"/>): it has nothing to check for them.
/// </summary>
internal static class TestQueueLabelGuard
{
    public static QueueLabelGuard WithoutTrackers() => new(
        Mock.Of<IProviderConfigStore>(),
        Mock.Of<IProviderFactory>(),
        new WorkItemStatusTransitionService(
            new WorkItemTransitionService(
                Mock.Of<IDbContextFactory<PipelineDbContext>>(), NullLogger<WorkItemTransitionService>.Instance),
            Mock.Of<IRunLifecycleManager>(),
            NullLogger<WorkItemStatusTransitionService>.Instance),
        TimeProvider.System,
        Serilog.Core.Logger.None);
}
