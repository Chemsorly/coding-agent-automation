using System.Runtime.InteropServices;
using CodingAgent.Pipeline;

namespace CodingAgent.Agent;

/// <summary>
/// Startup steps that keep the agent key away from the processes the worker starts, which run as the same user.
/// <c>Program.cs</c> calls them in a fixed order, before it builds the host.
/// </summary>
internal static class AgentProcessHardening
{
    /// <summary>Set to 0 in every agent image. The runtime reads it at startup, before any managed code.</summary>
    internal const string EnvDotnetEnableDiagnostics = "DOTNET_EnableDiagnostics";

    private const int PrSetDumpable = 4;

    /// <summary>
    /// Closes this process's <c>/proc/{pid}/environ</c>, <c>mem</c> and <c>fd</c> to other processes of the same
    /// user, and turns off crash dumps and debugger attach. Applies on Linux only; elsewhere it does nothing, so
    /// local development on Windows and macOS is unchanged.
    /// </summary>
    /// <returns><see langword="false"/> when the call failed.</returns>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(
        Justification = "prctl is a P/Invoke that cannot be called safely in unit tests on Linux; verified at image level by the next issue.")]
    internal static bool MarkProcessNotDumpable()
    {
        if (!OperatingSystem.IsLinux())
            return true;

        return SetProcessControl(PrSetDumpable, 0, 0, 0, 0) == 0;
    }

    /// <summary>
    /// Removes the agent key and the diagnostics setting from this process's environment, so child processes do
    /// not inherit them and <c>IConfiguration</c> never sees the key. On Linux .NET keeps its own copy of the
    /// environment, which <see cref="Environment.SetEnvironmentVariable(string, string?)"/> changes, while native
    /// code reads libc's, and a program that native code starts inherits libc's: both copies lose the variables.
    /// </summary>
    internal static void RemoveSecretsFromEnvironment()
    {
        foreach (var name in (string[])[AgentDefaults.EnvAgentApiKey, EnvDotnetEnableDiagnostics])
        {
            Environment.SetEnvironmentVariable(name, null);
            if (OperatingSystem.IsLinux())
                _ = UnsetNativeEnvironmentVariable(name); // fails only for a malformed name
        }
    }

    /// <summary>Linux <c>prctl(2)</c>; .NET has no managed equivalent.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "SYSLIB1054",
        Justification = "LibraryImport needs AllowUnsafeBlocks for the project; plain integers need no generated marshalling.")]
    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int SetProcessControl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    /// <summary>Linux <c>unsetenv(3)</c>: removes the variable from libc's environment, which .NET does not change.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "SYSLIB1054",
        Justification = "LibraryImport needs AllowUnsafeBlocks for the project; one UTF-8 string needs no generated marshalling.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101",
        Justification = "libc takes UTF-8, which LPUTF8Str marshals; CA2101 accepts only UTF-16, which libc cannot read.")]
    [DllImport("libc", EntryPoint = "unsetenv", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int UnsetNativeEnvironmentVariable([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
}
