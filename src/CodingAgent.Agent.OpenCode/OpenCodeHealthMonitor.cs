using System.Net.Http.Json;
using System.Text.Json;
using CodingAgent.Pipeline;
using Microsoft.Extensions.Hosting;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// Background service that periodically polls the OpenCode server's info endpoint and its running
/// sessions. Logs warnings when the server becomes unreachable or answers with something that is not
/// the v2 server info. Only registered when the agent container is configured to use the OpenCode provider.
/// </summary>
public sealed class OpenCodeHealthMonitor : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The sessions running at the last poll of <c>GET /api/session/active</c>; null before the first
    /// successful poll.
    /// </summary>
    internal IReadOnlyCollection<string>? LastActiveSessions { get; private set; }

    public OpenCodeHealthMonitor(IHttpClientFactory httpClientFactory, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _httpClientFactory = httpClientFactory;
        _logger = logger ?? Serilog.Log.Logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.Information("OpenCode health monitor started (polling every {Interval}s)", PollInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await CheckHealthAsync(stoppingToken);
            await PollSessionStatusAsync(stoppingToken);
        }

        _logger.Information("OpenCode health monitor stopped");
    }

    /// <summary>
    /// Internal entry point for testing. Delegates to the health check logic.
    /// </summary>
    internal Task CheckHealthInternalAsync(CancellationToken ct) => CheckHealthAsync(ct);

    /// <summary>
    /// Internal entry point for testing. Delegates to session status polling.
    /// </summary>
    internal Task PollSessionStatusInternalAsync(CancellationToken ct) => PollSessionStatusAsync(ct);

    private async Task CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient(AgentDefaults.OpenCodeHttpClientName);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            using var response = await client.GetAsync("/api/info", timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                _logger.Warning("OpenCode health check failed: HTTP {StatusCode}", (int)response.StatusCode);
                return;
            }

            if (await OpenCodeAgentProvider.ReadServerVersionAsync(response, timeoutCts.Token) is null)
            {
                _logger.Warning("OpenCode health check returned no server info");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down — don't log
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "OpenCode health check failed");
        }
    }

    private async Task PollSessionStatusAsync(CancellationToken ct)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient(AgentDefaults.OpenCodeHttpClientName);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            using var response = await client.GetAsync("/api/session/active", timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
                return;

            var active = await response.Content.ReadFromJsonAsync<OpenCodeData<Dictionary<string, JsonElement>>>(
                OpenCodeJson.JsonOptions, timeoutCts.Token);
            LastActiveSessions = active?.Data?.Keys.ToList() ?? [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down
        }
        catch (Exception)
        {
            // Non-critical — session status polling is best-effort diagnostic
        }
    }
}
