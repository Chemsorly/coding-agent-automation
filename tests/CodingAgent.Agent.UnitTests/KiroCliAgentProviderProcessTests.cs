using System.Diagnostics;
using AwesomeAssertions;
using Moq;
using KiroCliLib.Core;
using CodingAgent.Pipeline.Models;
using CodingAgent.Agent;
using CodingAgent.Agent.KiroCli;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Tests for process-spawning methods in KiroCliAgentProvider via IProcessStarter abstraction.
/// These tests spawn real /bin/sh processes and only run on Linux/macOS (CI environment).
/// </summary>
[Collection("EnvironmentVariables")]
public class KiroCliAgentProviderProcessTests
{
    private readonly Mock<IKiroCliOrchestrator> _mockOrchestrator = new();
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly Mock<IProcessStarter> _mockProcessStarter = new();

    private KiroCliAgentProvider CreateProvider(string? model = null, AgentEffortLevel effort = AgentEffortLevel.Auto) =>
        new(_mockOrchestrator.Object, _mockLogger.Object, model, "/usr/bin/fake", effort, _mockProcessStarter.Object);

    /// <summary>Starts a real process with controlled stdout, stderr, and exit code (cross-platform).</summary>
    private static Process StartShellProcess(string stdout = "", string stderr = "", int exitCode = 0)
    {
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
        {
            // On Windows, write stdout/stderr to temp files and type them to avoid cmd.exe escaping issues
            var stdoutFile = Path.GetTempFileName();
            var stderrFile = Path.GetTempFileName();
            File.WriteAllText(stdoutFile, stdout);
            File.WriteAllText(stderrFile, stderr);
            var script = $"type \"{stdoutFile}\" & type \"{stderrFile}\" 1>&2 & del \"{stdoutFile}\" & del \"{stderrFile}\" & exit /b {exitCode}";
            psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{script}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }
        else
        {
            // On Linux/macOS, use /bin/sh with base64 encoding to avoid quoting issues
            var stdoutB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(stdout));
            var stderrB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(stderr));
            var script = $"printf '%s' \"$(echo {stdoutB64} | base64 -d)\"; printf '%s' \"$(echo {stderrB64} | base64 -d)\" >&2; exit {exitCode}";
            psi = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                ArgumentList = { "-c", script },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }
        return Process.Start(psi)!;
    }

    // ─── ValidateAsync ───────────────────────────────────────────────────

    [Fact]
    public async Task ValidateAsync_ExitZero_DoesNotThrow()
    {
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => StartShellProcess(exitCode: 0));

        var provider = CreateProvider();
        var act = () => provider.ValidateAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task ValidateAsync_NonZeroWithStderr_ThrowsWithStderrMessage()
    {
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => StartShellProcess(stderr: "auth failed", exitCode: 1));

        var provider = CreateProvider();
        var act = () => provider.ValidateAsync(CancellationToken.None);

        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.WithMessage("*auth failed*");
    }

    [Fact]
    public async Task ValidateAsync_NonZeroWithEmptyStderr_ThrowsWithStdoutMessage()
    {
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => StartShellProcess(stdout: "check failed", stderr: "", exitCode: 1));

        var provider = CreateProvider();
        var act = () => provider.ValidateAsync(CancellationToken.None);

        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.WithMessage("*check failed*");
    }

    [Fact]
    public async Task ValidateAsync_NotLoggedIn_FailsOnWhoami()
    {
        // `doctor --all --strict` exits 0 while signed out; `whoami` does not.
        var arguments = new List<string>();
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Callback<ProcessStartInfo>(psi => arguments.Add(psi.Arguments))
            .Returns(() => StartShellProcess(stdout: "Not logged in", exitCode: 1));

        var act = () => CreateProvider().ValidateAsync(CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ProviderCredentialMissingException>();
        ex.Which.Credential.Should().Be(AgentCredentials.Kiro);
        ex.WithMessage("*not logged in*");
        arguments.Should().Equal("whoami");
    }

    [Fact]
    public async Task ValidateAsync_WhoamiFailsWithoutNotLoggedIn_ThrowsInvalidOperation()
    {
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => StartShellProcess(stderr: "network unreachable", exitCode: 1));

        var act = () => CreateProvider().ValidateAsync(CancellationToken.None);

        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.Which.Should().NotBeOfType<ProviderCredentialMissingException>();
    }

    [Fact]
    public async Task ValidateAsync_DoctorSaysNotLoggedIn_ThrowsInvalidOperation()
    {
        var calls = 0;
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => calls++ == 0
                ? StartShellProcess(exitCode: 0)
                : StartShellProcess(stdout: "Not logged in", exitCode: 1));

        var act = () => CreateProvider().ValidateAsync(CancellationToken.None);

        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.Which.Should().NotBeOfType<ProviderCredentialMissingException>();
    }

    [Theory]
    [InlineData("Not logged in", "", true)]
    [InlineData("", "error: NOT LOGGED IN", true)]
    [InlineData("logged in as x", "", false)]
    public void IsSignedOut_MatchesCaseInsensitive(string stdout, string stderr, bool expected)
    {
        KiroCliAgentProvider.IsSignedOut(stdout, stderr).Should().Be(expected);
    }

    private string _newestSession = "main-1";

    private List<(bool UseResume, string? SessionId)> RecordRunsAndListNewestSession(int exitCode = 0)
    {
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => StartShellProcess(stdout: $$"""[{"cwd":"/w","sessions":[{"sessionId":"{{_newestSession}}","updatedAt":"2026-10-10T15:00:00Z"}]}]"""));
        var calls = new List<(bool UseResume, string? SessionId)>();
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .Callback<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                (_, _, useResume, _, _, sessionId, _) => calls.Add((useResume, sessionId)))
            .ReturnsAsync(exitCode);
        return calls;
    }

    private static AgentRequest Continue(string prompt) => new() { Prompt = prompt, WorkspacePath = "/workspace", UseResume = true };

    [Theory]
    [InlineData(0)]
    [InlineData(3)] // e.g. an MCP startup failure before the session was touched
    public async Task ExecuteAsync_UseResume_ContinuesTheTrackedMainSessionById_ThoughANewerSessionIsListed(int exitCode)
    {
        var calls = RecordRunsAndListNewestSession(exitCode);
        var provider = CreateProvider();

        await provider.ExecuteAsync(Continue("analysis"), CancellationToken.None);   // starts the main session
        _newestSession = "reviewer-2"; // an isolated reviewer ran in the workspace since
        await provider.ExecuteAsync(Continue("refinement"), CancellationToken.None); // continues it by ID
        await provider.ExecuteAsync(Continue("codegen"), CancellationToken.None);

        calls.Should().Equal((false, null), (false, "main-1"), (false, "main-1"));
        (await provider.GetLatestSessionIdAsync("/workspace", CancellationToken.None)).Should().Be("main-1");
    }

    [Fact]
    public async Task ExecuteAsync_MainSessionThatCouldNotBeLoaded_IsReplacedByTheFreshSessionTheRunFellBackTo()
    {
        var calls = RecordRunsAndListNewestSession();
        var provider = CreateProvider();

        await provider.ExecuteAsync(Continue("analysis"), CancellationToken.None);
        _newestSession = "fresh-2";
        _mockOrchestrator.Setup(o => o.LastRunStartedFreshSession).Returns(true);
        await provider.ExecuteAsync(Continue("fix"), CancellationToken.None);
        _mockOrchestrator.Setup(o => o.LastRunStartedFreshSession).Returns(false);
        await provider.ExecuteAsync(Continue("summary"), CancellationToken.None);

        calls.Should().Equal((false, null), (false, "main-1"), (false, "fresh-2"));
    }

    [Fact]
    public async Task DisposeAsync_ClearsTheTrackedMainSession()
    {
        var calls = RecordRunsAndListNewestSession();
        var provider = CreateProvider();

        await provider.ExecuteAsync(Continue("analysis"), CancellationToken.None);
        calls.Should().Equal((false, (string?)null));

        await provider.DisposeAsync();
        await provider.ExecuteAsync(Continue("after"), CancellationToken.None);

        // A disposed provider no longer knows the workspace's main session and starts a fresh one.
        calls.Should().Equal((false, (string?)null), (false, (string?)null));
    }

    [Fact]
    public async Task EnsureSessionAsync_WhenTheWorkspaceHasAMainSession_KeepsItWithoutListingAgain()
    {
        RecordRunsAndListNewestSession();
        var provider = CreateProvider();
        await provider.ExecuteAsync(Continue("analysis"), CancellationToken.None); // tracks main-1
        _mockProcessStarter.Invocations.Clear();

        _newestSession = "reviewer-2"; // an isolated reviewer ran in the workspace since
        await provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        // The warm-up tracks the main session only when none is known.
        _mockProcessStarter.Verify(
            p => p.Start(It.Is<ProcessStartInfo>(psi => psi.Arguments.Contains("--list-sessions", StringComparison.Ordinal))),
            Times.Never);
        (await provider.GetLatestSessionIdAsync("/workspace", CancellationToken.None)).Should().Be("main-1");
    }

    [Fact]
    public async Task EnsureSessionAsync_WhenTheWorkspaceHasNoMainSession_TracksTheNewestListedSession()
    {
        var calls = RecordRunsAndListNewestSession();
        _newestSession = "first-session"; // the warm-up prompt started it
        var provider = CreateProvider();

        await provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        // The warm-up ran as a fresh call.
        calls.Should().Equal((false, (string?)null));

        // The newest session it listed became the workspace's main conversation: it is returned
        // without listing again, though a newer isolated session has run in the workspace since.
        _mockProcessStarter.Invocations.Clear();
        _newestSession = "reviewer-2";
        (await provider.GetLatestSessionIdAsync("/workspace", CancellationToken.None)).Should().Be("first-session");
        _mockProcessStarter.Verify(
            p => p.Start(It.Is<ProcessStartInfo>(psi => psi.Arguments.Contains("--list-sessions", StringComparison.Ordinal))),
            Times.Never);

        // A second warm-up neither runs nor lists again: the session is already established.
        await provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        calls.Should().Equal((false, (string?)null));
        _mockProcessStarter.Verify(p => p.Start(It.IsAny<ProcessStartInfo>()), Times.Never);
    }

    [Fact]
    public async Task GetHealthStatus_IdleAfterARun_ReportsTheRunsEndAsLastOutput()
    {
        RecordRunsAndListNewestSession();
        var provider = CreateProvider();
        provider.GetHealthStatus().LastOutputTime.Should().BeNull();

        await provider.ExecuteAsync(Continue("analysis"), CancellationToken.None);

        provider.GetHealthStatus().LastOutputTime.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ValidateAsync_NullProcess_ThrowsInvalidOperationException()
    {
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns((Process?)null);

        var provider = CreateProvider();
        var act = () => provider.ValidateAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Failed to start*");
    }

    [Fact]
    public async Task ValidateAsync_CancellationRequested_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Process starts but cancellation is already requested — WaitForExitAsync/ReadToEndAsync will throw
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => StartShellProcess(exitCode: 0));

        var provider = CreateProvider();
        var act = () => provider.ValidateAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ─── GetLatestSessionIdAsync ─────────────────────────────────────────

    [Fact]
    public async Task GetLatestSessionIdAsync_NullProcess_ReturnsNull()
    {
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns((Process?)null);

        var provider = CreateProvider();
        var result = await provider.GetLatestSessionIdAsync("/workspace", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetLatestSessionIdAsync_EmptyOutput_ReturnsNull()
    {
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => StartShellProcess(stdout: ""));

        var provider = CreateProvider();
        var result = await provider.GetLatestSessionIdAsync("/workspace", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetLatestSessionIdAsync_ListsSessionsAsJson_OnTheRunsEngine()
    {
        ProcessStartInfo? captured = null;
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Callback<ProcessStartInfo>(psi => captured = psi)
            .Returns(() => StartShellProcess(stdout: "[]"));

        await CreateProvider().GetLatestSessionIdAsync("/workspace", CancellationToken.None);

        captured!.Arguments.Should().Be("chat --agent-engine v2 --list-sessions --format json");
    }

    [Fact]
    public async Task GetLatestSessionIdAsync_JsonOnStdout_ReturnsTheNewestSession()
    {
        // kiro-cli 2.29.0 output for a workspace with two sessions, newest first.
        const string json =
            """[{"cwd":"/app/workspaces/w","sessions":[{"sessionId":"5cd7489d-9219-4ae4-a304-f8ff78d689de","source":"v2","title":"t","updatedAt":"2026-10-10T15:06:53.016Z","messageCount":4},{"sessionId":"af7a196c-8906-4c22-ab3f-00cdae373730","source":"v2","title":"t","updatedAt":"2026-10-10T15:06:01.371Z","messageCount":8}],"complete":true}]""";
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => StartShellProcess(stdout: json));

        var result = await CreateProvider().GetLatestSessionIdAsync("/workspace", CancellationToken.None);

        result.Should().Be("5cd7489d-9219-4ae4-a304-f8ff78d689de");
    }

    [Fact]
    public async Task GetLatestSessionIdAsync_PlainListOnStderr_ReturnsNull()
    {
        // The display format kiro-cli prints without --format json; it never yields an ID.
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Returns(() => StartShellProcess(stderr: "Chat sessions for /w:\nChat SessionId: 5cd7489d-9219-4ae4-a304-f8ff78d689de\n"));

        var result = await CreateProvider().GetLatestSessionIdAsync("/workspace", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetLatestSessionIdAsync_ExceptionThrown_LogsWarningAndReturnsNull()
    {
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
            .Throws(new IOException("process error"));

        var provider = CreateProvider();
        var result = await provider.GetLatestSessionIdAsync("/workspace", CancellationToken.None);

        result.Should().BeNull();
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.IsAny<string>(),
            It.IsAny<string>()), Times.Once);
    }

    // ─── OTEL env-var stripping ──────────────────────────────────────────

    /// <summary>
    /// Uses Moq Callback to capture the ProcessStartInfo before the mock "starts" the process,
    /// then asserts that ChildProcessEnvironment.StripTelemetry ran before the call.
    /// The test sets OTEL_* keys in the parent process so they land in the PSI copy.
    /// </summary>
    [Fact]
    public async Task ValidateAsync_DoesNotPassOtelEnvVarsToChildProcess()
    {
        const string otelKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
        var previous = Environment.GetEnvironmentVariable(otelKey);
        Environment.SetEnvironmentVariable(otelKey, "http://grafana.example.com:4317");
        try
        {
            ProcessStartInfo? captured = null;
            _mockProcessStarter
                .Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
                .Callback<ProcessStartInfo>(psi => captured = psi)
                .Returns(() => StartShellProcess(exitCode: 0));

            var provider = CreateProvider();
            await provider.ValidateAsync(CancellationToken.None);

            captured.Should().NotBeNull("the process starter must have been called");
            // OTEL key must have been stripped before Start() was called
            captured!.Environment.ContainsKey(otelKey).Should().BeFalse(
                "OTEL vars must be stripped before handing PSI to IProcessStarter");
            // Non-telemetry content is still present (proves strip ran, not a no-op)
            captured.Environment.ContainsKey("PATH").Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(otelKey, previous);
        }
    }

    [Fact]
    public async Task GetLatestSessionIdAsync_DoesNotPassOtelEnvVarsToChildProcess()
    {
        const string otelKey = "OTEL_SERVICE_NAME";
        var previous = Environment.GetEnvironmentVariable(otelKey);
        Environment.SetEnvironmentVariable(otelKey, "coding-agent-worker-test");
        try
        {
            ProcessStartInfo? captured = null;
            _mockProcessStarter
                .Setup(p => p.Start(It.IsAny<ProcessStartInfo>()))
                .Callback<ProcessStartInfo>(psi => captured = psi)
                .Returns(() => StartShellProcess(stdout: "session-id-123456789\n", exitCode: 0));

            var provider = CreateProvider();
            await provider.GetLatestSessionIdAsync("/workspace", CancellationToken.None);

            captured.Should().NotBeNull("the process starter must have been called");
            captured!.Environment.ContainsKey(otelKey).Should().BeFalse(
                "OTEL vars must be stripped before handing PSI to IProcessStarter");
            captured.Environment.ContainsKey("PATH").Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(otelKey, previous);
        }
    }

    // ─── GetHealthStatus ─────────────────────────────────────────────────

    [Fact]
    public void GetHealthStatus_MapsOrchestratorProperties()
    {
        _mockOrchestrator.Setup(o => o.IsExecuting).Returns(true);
        _mockOrchestrator.Setup(o => o.ActiveProcessId).Returns(1234);
        _mockOrchestrator.Setup(o => o.IsActiveProcessAlive).Returns(true);
        var lastOutput = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        _mockOrchestrator.Setup(o => o.LastOutputTime).Returns(lastOutput);

        var provider = CreateProvider();
        var status = provider.GetHealthStatus();

        status.IsExecuting.Should().BeTrue();
        status.ProcessId.Should().Be(1234);
        status.IsProcessAlive.Should().BeTrue();
        status.LastOutputTime.Should().Be(lastOutput);
    }

    // ─── ExecuteAsync external cancellation ──────────────────────────────

    [Fact]
    public async Task ExecuteAsync_ExternalCancellation_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();

        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .Returns<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                async (_, _, _, ct, _, _, _) =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0;
                });

        var provider = CreateProvider();
        var request = new AgentRequest
        {
            Prompt = "test",
            WorkspacePath = "/ws",
            UseResume = true, // Use shared orchestrator so mock handles cancellation
            Timeout = TimeSpan.FromSeconds(30) // Long timeout — not the cause of cancellation
        };

        // Cancel externally after a short delay
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        var act = () => provider.ExecuteAsync(request, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
