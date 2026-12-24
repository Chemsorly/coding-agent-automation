using System.Diagnostics;
using System.Net;
using System.Text;
using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline;
using Moq;

namespace CodingAgent.Agent.UnitTests.OpenCode;

[Collection("EnvironmentVariables")]
public class OpenCodeServerProcessTests
{
    [Fact]
    public void BuildStartInfo_RemovesAgentKeyAndDiagnostics()
    {
        var savedKey = Environment.GetEnvironmentVariable(AgentDefaults.EnvAgentApiKey);
        var savedDiagnostics = Environment.GetEnvironmentVariable("DOTNET_EnableDiagnostics");
        try
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, "canary-key");
            Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", "0");

            var startInfo = OpenCodeServerProcess.BuildStartInfo(null);

            startInfo.Environment.Should().NotContainKey(AgentDefaults.EnvAgentApiKey);
            startInfo.Environment.Should().NotContainKey("DOTNET_EnableDiagnostics");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, savedKey);
            Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", savedDiagnostics);
        }
    }

    [Fact]
    public void BuildStartInfo_AddsSecrets()
    {
        var startInfo = OpenCodeServerProcess.BuildStartInfo(new Dictionary<string, string>
        {
            ["API_TOKEN"] = "value-1234"
        });

        startInfo.Environment["API_TOKEN"].Should().Be("value-1234");
        startInfo.FileName.Should().Be("/usr/bin/tini");
        startInfo.ArgumentList.Should().Equal("-s", "--", "opencode", "serve", "--port", "4096", "--hostname", "127.0.0.1");
        startInfo.WorkingDirectory.Should().Be(string.Empty);
    }

    [Fact]
    public void BuildStartInfo_RemovesTelemetrySettings()
    {
        var savedHeaders = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_HEADERS");
        var savedEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        var savedServiceName = Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME");
        var savedTraceParent = Environment.GetEnvironmentVariable("TRACEPARENT");
        try
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_HEADERS", "canary-token");
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:4318");
            Environment.SetEnvironmentVariable("OTEL_SERVICE_NAME", "canary-service");
            Environment.SetEnvironmentVariable("TRACEPARENT", "canary-trace");

            var startInfo = OpenCodeServerProcess.BuildStartInfo(null);

            startInfo.Environment.Should().NotContainKey("OTEL_EXPORTER_OTLP_HEADERS");
            startInfo.Environment.Should().NotContainKey("OTEL_EXPORTER_OTLP_ENDPOINT");
            startInfo.Environment.Should().NotContainKey("OTEL_SERVICE_NAME");
            startInfo.Environment.Should().NotContainKey("TRACEPARENT");
            Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME").Should().Be("canary-service");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_HEADERS", savedHeaders);
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", savedEndpoint);
            Environment.SetEnvironmentVariable("OTEL_SERVICE_NAME", savedServiceName);
            Environment.SetEnvironmentVariable("TRACEPARENT", savedTraceParent);
        }
    }

    [Fact]
    public void BuildStartInfo_KeepsASecretNamedLikeATelemetrySetting()
    {
        var savedServiceName = Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME");
        try
        {
            Environment.SetEnvironmentVariable("OTEL_SERVICE_NAME", "canary-service");

            var startInfo = OpenCodeServerProcess.BuildStartInfo(new Dictionary<string, string>
            {
                ["OTEL_SERVICE_NAME"] = "from-secret"
            });

            startInfo.Environment["OTEL_SERVICE_NAME"].Should().Be("from-secret");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OTEL_SERVICE_NAME", savedServiceName);
        }
    }

    [Fact]
    public async Task WaitUntilHealthy_ReturnsBody_WhenInfoHasVersion()
    {
        var password = "test-password";
        string? requestPath = null;
        string? authScheme = null;
        string? authParameter = null;
        var handler = new StubHandler(request =>
        {
            requestPath = request.RequestUri?.AbsolutePath;
            authScheme = request.Headers.Authorization?.Scheme;
            authParameter = request.Headers.Authorization?.Parameter;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"version\":\"2.5.1\"}")
            };
        });

        var body = await OpenCodeServerProcess.WaitUntilHealthyAsync(
            handler, password, () => false,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(10), CancellationToken.None);

        body.Should().Contain("\"version\"");
        requestPath.Should().Be("/api/info");
        authScheme.Should().Be("Basic");
        authParameter.Should().Be(Convert.ToBase64String(Encoding.UTF8.GetBytes($"opencode:{password}")));
    }

    [Fact]
    public async Task WaitUntilHealthy_KeepsPolling_WhenBodyHasNoVersion()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            var body = calls < 3 ? "<html>" : "{\"version\":\"2.5.1\"}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            };
        });

        var result = await OpenCodeServerProcess.WaitUntilHealthyAsync(
            handler, "test-password", () => false,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(10), CancellationToken.None);

        result.Should().Contain("\"version\"");
        calls.Should().Be(3);
    }

    [Fact]
    public async Task WaitUntilHealthy_Throws_WhenProcessExited()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"version\":\"2.5.1\"}")
        });

        var act = () => OpenCodeServerProcess.WaitUntilHealthyAsync(
            handler, "test-password", () => true,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(10), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*exited unexpectedly*");
    }

    [Fact]
    public async Task WaitUntilHealthy_Retries_AfterHttpRequestException()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            if (calls < 3)
                throw new HttpRequestException("connection refused");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"version\":\"2.5.1\"}")
            };
        });

        var body = await OpenCodeServerProcess.WaitUntilHealthyAsync(
            handler, "test-password", () => false,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(10), CancellationToken.None);

        body.Should().Contain("\"version\"");
        calls.Should().Be(3);
    }

    [Fact]
    public async Task WaitUntilHealthy_Throws_AfterMaxWait()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var maxWait = TimeSpan.FromMilliseconds(200);
        var stopwatch = Stopwatch.StartNew();

        var act = () => OpenCodeServerProcess.WaitUntilHealthyAsync(
            handler, "test-password", () => false,
            maxWait, TimeSpan.FromMilliseconds(20), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*did not become healthy*");
        calls.Should().BeGreaterThan(1);
        stopwatch.Elapsed.Should().BeGreaterThanOrEqualTo(maxWait);
    }

    [Fact]
    public async Task WaitUntilHealthy_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(_ =>
        {
            cts.CancelAfter(TimeSpan.FromMilliseconds(30));
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var stopwatch = Stopwatch.StartNew();

        var act = () => OpenCodeServerProcess.WaitUntilHealthyAsync(
            handler, "test-password", () => false,
            TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void IsEnabled_IsFalse_WhenVariableAbsent()
    {
        var savedStart = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer);
        var savedPassword = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword);
        try
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer, null);

            OpenCodeServerProcess.IsEnabled().Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer, savedStart);
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword, savedPassword);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EnsureServerPassword_SetsFortyEightChars_WhenEnabledAndMissing(string? missingPassword)
    {
        var savedStart = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer);
        var savedPassword = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword);
        try
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer, "true");
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword, missingPassword);

            OpenCodeServerProcess.EnsureServerPassword();

            var password = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword);
            password.Should().NotBeNull();
            password!.Length.Should().Be(48);
            password.Should().MatchRegex("^[A-Za-z0-9]{48}$");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer, savedStart);
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword, savedPassword);
        }
    }

    [Fact]
    public void EnsureServerPassword_KeepsExisting()
    {
        var savedStart = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer);
        var savedPassword = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword);
        try
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer, "true");
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword, "existing-password");

            OpenCodeServerProcess.EnsureServerPassword();

            Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword).Should().Be("existing-password");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer, savedStart);
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword, savedPassword);
        }
    }

    [Fact]
    public void EnsureServerPassword_DoesNothing_WhenDisabled()
    {
        var savedStart = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer);
        var savedPassword = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword);
        try
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer, null);
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword, null);

            OpenCodeServerProcess.EnsureServerPassword();

            Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword).Should().BeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeStartServer, savedStart);
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword, savedPassword);
        }
    }

    [Fact]
    public async Task DisposeAsync_WithoutProcess_DoesNothingTwice()
    {
        var sut = new OpenCodeServerProcess(Mock.Of<Serilog.ILogger>());

        var act = async () =>
        {
            await sut.DisposeAsync();
            await sut.DisposeAsync();
        };

        await act.Should().NotThrowAsync();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
