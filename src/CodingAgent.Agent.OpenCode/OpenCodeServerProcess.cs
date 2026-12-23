using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Pipeline;
using KiroCliLib.Core;

namespace CodingAgent.Agent.OpenCode;

public interface IOpenCodeServer
{
    /// <summary>Starts the server once and waits until it is healthy; later calls return at once.</summary>
    Task StartAsync(IReadOnlyDictionary<string, string>? secrets, CancellationToken ct);
}

public sealed class OpenCodeServerProcess : IOpenCodeServer, IAsyncDisposable
{
    private readonly Serilog.ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private bool _started;
    private int _disposed;

    public OpenCodeServerProcess(Serilog.ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public static bool IsEnabled() =>
        string.Equals(
            Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer),
            "true",
            StringComparison.OrdinalIgnoreCase);

    public static void EnsureServerPassword()
    {
        if (!IsEnabled())
            return;

        var existing = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword);
        if (!string.IsNullOrEmpty(existing))
            return;

        Environment.SetEnvironmentVariable(
            AgentDefaults.EnvOpenCodeServerPassword,
            RandomNumberGenerator.GetString(
                "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 48));
    }

    internal static ProcessStartInfo BuildStartInfo(IReadOnlyDictionary<string, string>? secrets)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/tini",
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-s");
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add("opencode");
        startInfo.ArgumentList.Add("serve");
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add("4096");
        startInfo.ArgumentList.Add("--hostname");
        startInfo.ArgumentList.Add("127.0.0.1");

        startInfo.Environment.Remove(AgentDefaults.EnvAgentApiKey);
        startInfo.Environment.Remove("DOTNET_EnableDiagnostics");
        // Before the secrets: the server's tools must not get the OTLP write token or report test hosts as the worker,
        // but a project secret deliberately named OTEL_* must survive.
        ChildProcessEnvironment.StripTelemetry(startInfo);

        if (secrets is not null)
        {
            foreach (var (key, value) in secrets)
                startInfo.Environment[key] = value;
        }

        return startInfo;
    }

    internal static async Task<string> WaitUntilHealthyAsync(
        HttpMessageHandler handler,
        string password,
        Func<bool> hasExited,
        TimeSpan maxWait,
        TimeSpan pollInterval,
        CancellationToken ct)
    {
        using var client = new HttpClient(handler, disposeHandler: false);
        var stopwatch = Stopwatch.StartNew();
        var infoUrl = AgentDefaults.OpenCodeBaseUrl + "/api/info";
        var authorization = Convert.ToBase64String(Encoding.UTF8.GetBytes($"opencode:{password}"));

        while (true)
        {
            if (hasExited())
                throw new InvalidOperationException("OpenCode server process exited unexpectedly");

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, infoUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", authorization);
                request.Headers.ConnectionClose = true;

                using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptTimeout.CancelAfter(TimeSpan.FromSeconds(5));

                using var response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, attemptTimeout.Token)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var body = await response.Content.ReadAsStringAsync(attemptTimeout.Token).ConfigureAwait(false);
                    if (body.Contains("\"version\"", StringComparison.Ordinal))
                        return body;
                }
            }
            catch (HttpRequestException)
            {
                // The server is not accepting connections yet; the next attempt retries.
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The per-attempt timeout elapsed; the next attempt retries.
            }

            if (stopwatch.Elapsed >= maxWait)
                throw new InvalidOperationException(
                    $"OpenCode server did not become healthy within {maxWait.TotalSeconds:0} seconds");

            await Task.Delay(pollInterval, ct).ConfigureAwait(false);
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Starts the opencode binary; verified by dockerfiles/agent-image-check.sh")]
    public async Task StartAsync(IReadOnlyDictionary<string, string>? secrets, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started)
                return;

            _logger.Information("Starting OpenCode server with {SecretCount} secret(s)", secrets?.Count ?? 0);
            var process = Process.Start(BuildStartInfo(secrets))
                ?? throw new InvalidOperationException("OpenCode server process exited unexpectedly");
            _process = process;
            var healthy = false;
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var handler = new SocketsHttpHandler();
                var password = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword) ?? string.Empty;
                var info = await WaitUntilHealthyAsync(
                    handler,
                    password,
                    () => process.HasExited,
                    TimeSpan.FromSeconds(90),
                    TimeSpan.FromSeconds(1),
                    ct).ConfigureAwait(false);
                stopwatch.Stop();
                healthy = true;
                _started = true;
                _logger.Information(
                    "OpenCode server is healthy (took {Seconds}s): {Info}",
                    stopwatch.Elapsed.TotalSeconds,
                    info);
            }
            finally
            {
                if (!healthy)
                {
                    try
                    {
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException)
                    {
                        // The process already exited; nothing left to stop.
                    }
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Starts the opencode binary; verified by dockerfiles/agent-image-check.sh")]
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var process = _process;
            _process = null;
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(5000);
                    }
                }
                catch (InvalidOperationException)
                {
                    // The process already exited.
                }

                process.Dispose();
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
