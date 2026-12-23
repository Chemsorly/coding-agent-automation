using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Pipeline;
using KiroCliLib.Core;
using Microsoft.Extensions.Configuration;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="AgentProcessHardening"/>.
/// </summary>
[Collection("EnvironmentVariables")]
public class AgentProcessHardeningTests
{
    // ── RemoveSecretsFromEnvironment ─────────────────────────────────────────

    [Fact]
    public void RemoveSecretsFromEnvironment_RemovesTheKeyAndTheDiagnosticsSetting()
    {
        var savedKey = Environment.GetEnvironmentVariable(AgentDefaults.EnvAgentApiKey);
        var savedDiag = Environment.GetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics);
        try
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, "canary-key");
            Environment.SetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, "0");

            AgentProcessHardening.RemoveSecretsFromEnvironment();

            Environment.GetEnvironmentVariable(AgentDefaults.EnvAgentApiKey).Should().BeNull();
            Environment.GetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics).Should().BeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, savedKey);
            Environment.SetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, savedDiag);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AfterRemoval_AChildProcessDoesNotInheritEither(bool touchEnvironment)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var savedKey = Environment.GetEnvironmentVariable(AgentDefaults.EnvAgentApiKey);
        var savedDiag = Environment.GetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics);
        try
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, "canary-key");
            Environment.SetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, "0");

            AgentProcessHardening.RemoveSecretsFromEnvironment();

            var psi = new ProcessStartInfo("/usr/bin/env")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
            };

            if (touchEnvironment)
                ChildProcessEnvironment.StripTelemetry(psi);

            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            output.Should().NotContain("AGENT_API_KEY=");
            output.Should().NotContain("DOTNET_EnableDiagnostics=");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, savedKey);
            Environment.SetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, savedDiag);
        }
    }

    [Fact]
    public void AfterRemoval_NativeCodeNeitherReadsTheKeyNorPassesItOnToTheProgramsItStarts()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var savedKey = Environment.GetEnvironmentVariable(AgentDefaults.EnvAgentApiKey);
        var savedDiag = Environment.GetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics);
        var savedNativeKey = GetNativeVariable(AgentDefaults.EnvAgentApiKey);
        var savedNativeDiag = GetNativeVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics);
        var childEnvironmentFile = Path.Combine(Path.GetTempPath(), $"native-child-environment-{Guid.NewGuid():N}");
        try
        {
            // In a pod both arrive through exec, so libc's environment holds them as well as .NET's copy.
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, "canary-key");
            Environment.SetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, "0");
            SetNativeVariable(AgentDefaults.EnvAgentApiKey, "canary-key");
            SetNativeVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, "0");
            GetNativeVariable(AgentDefaults.EnvAgentApiKey).Should().Be("canary-key", "positive control: native code sees the key before the removal");

            AgentProcessHardening.RemoveSecretsFromEnvironment();

            GetNativeVariable(AgentDefaults.EnvAgentApiKey).Should().BeNull();
            GetNativeVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics).Should().BeNull();

            // system(3) starts /bin/sh with libc's environment, as a native library does when it starts a program.
            RunNativeShellCommand($"env > '{childEnvironmentFile}'").Should().Be(0);
            var childEnvironment = File.ReadAllText(childEnvironmentFile);
            childEnvironment.Should().Contain("PATH=", "positive control: the child's environment was written");
            childEnvironment.Should().NotContain("AGENT_API_KEY=");
            childEnvironment.Should().NotContain("DOTNET_EnableDiagnostics=");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, savedKey);
            Environment.SetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, savedDiag);
            RestoreNativeVariable(AgentDefaults.EnvAgentApiKey, savedNativeKey);
            RestoreNativeVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, savedNativeDiag);
            File.Delete(childEnvironmentFile);
        }
    }

    [Fact]
    public void AfterRemoval_ConfigurationDoesNotHaveTheKey()
    {
        var savedKey = Environment.GetEnvironmentVariable(AgentDefaults.EnvAgentApiKey);
        var savedDiag = Environment.GetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics);
        try
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, "canary-key");

            AgentProcessHardening.RemoveSecretsFromEnvironment();

            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();

            configuration[AgentDefaults.EnvAgentApiKey].Should().BeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, savedKey);
            Environment.SetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, savedDiag);
        }
    }

    [Fact]
    public async Task ResolveAsync_StillReturnsTheKey_AfterWhichRemovalDoesNotChangeTheConfig()
    {
        var savedKey = Environment.GetEnvironmentVariable(AgentDefaults.EnvAgentApiKey);
        var savedUrl = Environment.GetEnvironmentVariable(AgentDefaults.EnvOrchestratorUrl);
        var savedDiag = Environment.GetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics);
        try
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, "canary-key");
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOrchestratorUrl, "http://localhost:5000");

            var config = await AgentStartupConfig.ResolveAsync(["--mode=chat"]);

            AgentProcessHardening.RemoveSecretsFromEnvironment();

            config.AgentApiKey.Should().Be("canary-key");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentDefaults.EnvAgentApiKey, savedKey);
            Environment.SetEnvironmentVariable(AgentDefaults.EnvOrchestratorUrl, savedUrl);
            Environment.SetEnvironmentVariable(AgentProcessHardening.EnvDotnetEnableDiagnostics, savedDiag);
        }
    }

    [Fact]
    public void MarkProcessNotDumpable_OnOtherSystems_DoesNothing()
    {
        // Never call MarkProcessNotDumpable on Linux in a test: prctl(PR_SET_DUMPABLE, 0)
        // marks the test runner process itself as non-dumpable for the rest of the run,
        // which breaks coverage tooling and crash analysis.
        if (OperatingSystem.IsLinux())
            return;

        AgentProcessHardening.MarkProcessNotDumpable().Should().BeTrue();
    }

    // ── libc's own environment (Linux), which .NET's Environment API does not change ──

    private static string? GetNativeVariable(string name) => Marshal.PtrToStringUTF8(NativeGetEnv(name));

    private static void SetNativeVariable(string name, string value) =>
        NativeSetEnv(name, value, 1).Should().Be(0, $"setenv({name}) must succeed");

    private static void RestoreNativeVariable(string name, string? value)
    {
        if (value is null)
            _ = NativeUnsetEnv(name);
        else
            SetNativeVariable(name, value);
    }

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Test helper; plain strings and integers.")]
    [DllImport("libc", EntryPoint = "getenv")]
    private static extern IntPtr NativeGetEnv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Test helper; plain strings and integers.")]
    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int NativeSetEnv(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Test helper; plain strings and integers.")]
    [DllImport("libc", EntryPoint = "unsetenv")]
    private static extern int NativeUnsetEnv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Test helper; plain strings and integers.")]
    [DllImport("libc", EntryPoint = "system")]
    private static extern int RunNativeShellCommand([MarshalAs(UnmanagedType.LPUTF8Str)] string command);
}
