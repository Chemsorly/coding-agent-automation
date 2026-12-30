namespace CodingAgent.Agent.UnitTests.Executors;

/// <summary>
/// Reads the steering files an executor wrote. All three agent tools use the same two file names.
/// </summary>
internal static class SteeringTestFiles
{
    /// <summary>The project and the repository steering file in <paramref name="directory"/>; null for a missing one.</summary>
    public static (string? Project, string? Repo) Read(string directory) =>
        (ReadIfExists(directory, "pipeline-project.md"), ReadIfExists(directory, "pipeline-repo.md"));

    private static string? ReadIfExists(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }
}
