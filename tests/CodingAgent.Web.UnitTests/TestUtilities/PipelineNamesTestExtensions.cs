using CodingAgent.Contracts.Ui;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CodingAgent.Web.UnitTests.TestUtilities;

public static class PipelineNamesTestExtensions
{
    public static IServiceCollection AddPipelineNames(this IServiceCollection services, params UiPipelineName[] names)
    {
        var config = new Mock<IUiConfigClient>();
        config.Setup(c => c.GetPipelineNamesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(names);
        return services.AddSingleton(new PipelineNames(config.Object, NullLogger<PipelineNames>.Instance));
    }
}
