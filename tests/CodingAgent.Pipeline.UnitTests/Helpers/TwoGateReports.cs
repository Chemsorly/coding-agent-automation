using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Helpers;

/// <summary>
/// A report of two configured quality gates that passed locally, for the tests of the paths that add or replace the
/// external CI result.
/// </summary>
internal static class TwoGateReports
{
    public const string ApiGate = "API (dotnet)";
    public const string UiGate = "UI (npm)";

    /// <summary>Long ago, so a new report that keeps the timestamp of its input shows.</summary>
    private static readonly DateTime InputTimestamp = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static QualityGateReport Passing(GateResult? externalCi = null)
    {
        var local = QualityGateValidator.BuildAggregateReport(
        [
            ConfiguredGate("qgc-api", ApiGate),
            ConfiguredGate("qgc-ui", UiGate)
        ]);

        return new QualityGateReport
        {
            Compilation = local.Compilation,
            Tests = local.Tests,
            QgcResults = local.QgcResults,
            ExternalCi = externalCi,
            Timestamp = InputTimestamp
        };
    }

    /// <summary>A failed CI result of an earlier attempt. Its details differ from those of every new result.</summary>
    public static GateResult StaleCiGate() => new() { GateName = "External CI", Passed = false, Details = "stale" };

    /// <summary>
    /// Asserts that <paramref name="result"/> is a new report with the local results of <paramref name="input"/>.
    /// </summary>
    public static void ShouldKeepLocalResultsOf(this QualityGateReport result, QualityGateReport input)
    {
        result.QgcResults.Should().Equal(input.QgcResults);
        result.Compilation.Should().BeSameAs(input.Compilation);
        result.Tests.Should().BeSameAs(input.Tests);
        result.Timestamp.Should().BeAfter(input.Timestamp);
    }

    private static QgcExecutionResult ConfiguredGate(string qgcId, string displayName) => new()
    {
        QgcId = qgcId,
        DisplayName = displayName,
        Compilation = new GateResult { GateName = "Compilation", Passed = true },
        Tests = new GateResult { GateName = "Tests", Passed = true }
    };
}
