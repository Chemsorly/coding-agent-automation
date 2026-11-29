using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Agent.ModelListing;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Agent.UnitTests.ModelListing;

/// <summary>
/// Spec 058 DD7, req 2.5: <see cref="KiroModelLister"/> runs <c>kiro-cli chat --list-models --format json</c> as
/// <c>ChatJobExecutor</c> did before (its tests moved here) and <see cref="KiroModelListParser"/> reads the answer.
/// </summary>
[Collection("EnvironmentVariables")]
public sealed class KiroModelListerTests
{
    // Runs a real, portable process that prints the given text and exits with the given code, in place of kiro-cli.
    private static Func<ProcessStartInfo, Process?> Printing(string text, int exitCode, List<ProcessStartInfo>? started = null) => psi =>
    {
        started?.Add(psi);
        var file = Path.Combine(Path.GetTempPath(), $"kiro-models-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, text);
        var replacement = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", $"/c type \"{file}\" & exit {exitCode}")
            : new ProcessStartInfo("/bin/sh", $"-c \"cat '{file}'; exit {exitCode}\"");
        replacement.RedirectStandardOutput = true;
        replacement.RedirectStandardError = true;
        replacement.UseShellExecute = false;
        return Process.Start(replacement);
    };

    [Fact]
    public async Task ListModelsAsync_ParsesTheModels_Req2_5()
    {
        var started = new List<ProcessStartInfo>();
        var lister = new KiroModelLister(Printing(
            """{"models":[{"model_id":"claude-sonnet-4.6","description":"Balanced","rate_multiplier":1.3},{"model_id":"auto"}]}""",
            0, started));

        var models = await lister.ListModelsAsync(CancellationToken.None);

        models.Select(m => m.ModelId).Should().Equal("claude-sonnet-4.6", "auto");
        models[0].Description.Should().Be("Balanced");
        models[0].RateMultiplier.Should().Be(1.3);
        started.Single().Arguments.Should().Be("chat --list-models --format json");
    }

    // Moved from ChatJobExecutorTests.HandleFetchModelsAsync_NonZeroExit_CompletesWithoutThrowing; DD7 error text.
    [Fact]
    public async Task ListModelsAsync_NonZeroExit_ThrowsWithTheExitCode_DD7()
    {
        var lister = new KiroModelLister(Printing("not used", 3));

        var act = () => lister.ListModelsAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<AgentModelListException>()).Which.Message.Should().StartWith("kiro-cli exited with code 3: ");
    }

    // Moved from ChatJobExecutorTests.HandleFetchModelsAsync_DoesNotPassOtelEnvVarsToChildProcess.
    [Fact]
    public async Task ListModelsAsync_DoesNotPassOtelEnvVarsToTheChildProcess()
    {
        const string otelKey = "OTEL_EXPORTER_OTLP_HEADERS";
        var previous = Environment.GetEnvironmentVariable(otelKey);
        Environment.SetEnvironmentVariable(otelKey, "Authorization=Bearer secret-token");
        try
        {
            ProcessStartInfo? captured = null;
            var lister = new KiroModelLister(psi => { captured = psi; return null; });

            var act = () => lister.ListModelsAsync(CancellationToken.None);

            (await act.Should().ThrowAsync<AgentModelListException>()).Which.Message.Should().Be("Failed to start kiro-cli process.");
            captured!.Environment.ContainsKey(otelKey).Should().BeFalse("OTEL vars must be stripped before the process starts");
            captured.Environment.ContainsKey("PATH").Should().BeTrue();
            captured.FileName.Should().Be(Environment.GetEnvironmentVariable(AgentDefaults.EnvKiroCliPath) ?? AgentDefaults.KiroCliPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable(otelKey, previous);
        }
    }

    [Fact]
    public void Parse_WithoutAModelsProperty_ReturnsNoModels() =>
        KiroModelListParser.Parse("""{"other":1}""").Should().BeEmpty();

    [Fact]
    public void Parse_DefaultsDescriptionAndRateMultiplier()
    {
        var model = KiroModelListParser.Parse("""{"models":[{"model_id":"m"}]}""").Single();

        model.Description.Should().BeEmpty();
        model.RateMultiplier.Should().Be(1.0);
    }

    [Fact]
    public void Parse_InvalidJson_Throws() =>
        FluentActions.Invoking(() => KiroModelListParser.Parse("{not json")).Should().Throw<JsonException>();
}
