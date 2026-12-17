using MessagePack;

namespace CodingAgent.Pipeline.Models;

[MessagePackObject]
public sealed class GateResult
{
    // Key(0) is retired (was CoveragePercent). Do not reuse to avoid deserialization issues with existing data.

    [Key(1)]
    public string? Details { get; init; }

    [Key(2)]
    public required string GateName { get; init; }

    [Key(3)]
    public required bool Passed { get; init; }

    // Key(4) is retired (was QuarantinedTestNames). Do not reuse to avoid deserialization issues with existing data.

    [Key(5)]
    public int? TestsFailed { get; init; }

    [Key(6)]
    public int? TestsPassed { get; init; }

    // Key(7) is retired (was TestsQuarantined). Do not reuse to avoid deserialization issues with existing data.

    [Key(8)]
    public int? TestsSkipped { get; init; }

    /// <summary>
    /// Indicates a probable infrastructure failure (OOM, container kill, pipe drain timeout)
    /// rather than a code-level test failure. Null means unknown/not applicable.
    /// Only set for the Tests gate.
    /// </summary>
    [Key(9)]
    public bool? IsInfrastructureFailure { get; init; }

    /// <summary>Names of failed tests from the TRX output (at most 20). Wire-compat: additive.</summary>
    [Key(10)]
    public IReadOnlyList<string>? FailedTestNames { get; init; }

    /// <summary>True when this External CI result comes from a CI run that finished with failed jobs, so re-running
    /// the same code can tell a flaky run from a real failure. Null for every other gate. Wire-compat: additive.</summary>
    [Key(11)]
    public bool? FromCompletedCiRun { get; init; }
}
