using CodingAgent.Infrastructure.Telemetry;
using CodingAgent.Pipeline;
using Serilog;
using Serilog.Events;

namespace CodingAgent.Api;

/// <summary>
/// Extension methods for configuring Serilog on the Pipeline API host builder.
/// </summary>
internal static class ApiSerilogRegistration
{
    /// <summary>
    /// Configures Serilog with environment-variable-driven log levels,
    /// span enrichment, console output, and conditional OTLP export.
    /// Service name defaults to "coding-agent-api" (Req 8.4).
    /// </summary>
    public static IHostBuilder ConfigureApiSerilog(this IHostBuilder hostBuilder)
    {
        var logLevel = LogLevelParser.Parse(
            Environment.GetEnvironmentVariable(AgentDefaults.EnvLogLevel),
            LogEventLevel.Information);
        var dbLogLevel = LogLevelParser.Parse(
            Environment.GetEnvironmentVariable("DB_LOG_LEVEL"),
            LogEventLevel.Warning);

        hostBuilder.UseSerilog((ctx, lc) => lc
            .ApplyHostDefaults(logLevel)
            // Longer prefix wins over the shared Microsoft.AspNetCore override — EF Core
            // database command logging is controlled separately via DB_LOG_LEVEL.
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", dbLogLevel)
            .MinimumLevel.Override("Npgsql", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
            // Hides the framework's own authentication messages.
            .MinimumLevel.Override("Microsoft.AspNetCore.Authentication", LogEventLevel.Error)
            // ASP.NET Core logs each authentication result under the handler's name; an override replaces
            // the global level, so a stricter LOG_LEVEL must still win.
            .MinimumLevel.Override("CodingAgent.AgentGateway.AgentApiKeyAuthHandler", (LogEventLevel)Math.Max((int)logLevel, (int)LogEventLevel.Information))
            // NOTE [WARNING] The new `CodingAgent.AgentGateway.AgentApiKeyAuthHandler` level override and its `Math.Max(logLevel, Information)` logic have no test at all. Reverting the override, or changing `Max` to `Min` (letting Debug/Verbose win over Information), leaves the entire suite green, including the existing `ApiSerilogRegistrationSmokeTests` which only assert no-throw. Add a test that builds the logger configuration (or configures and inspects the Serilog level switches) for both `LOG_LEVEL=Debug` (handler override must be Information) and `LOG_LEVEL=Error` (handler override must remain Error so the stricter level wins).
            // #4982: the MCP SDK logs several lines per request; McpToolCallFilter logs the one that says who called what.
            // A tool that throws still logs its error.
            .MinimumLevel.Override("ModelContextProtocol", LogEventLevel.Warning)
            .WriteToHostConsole()
            .WriteToOtlpIfConfigured("coding-agent-api", ctx.HostingEnvironment.EnvironmentName));

        return hostBuilder;
    }
}
