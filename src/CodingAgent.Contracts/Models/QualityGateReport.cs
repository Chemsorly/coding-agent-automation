using MessagePack;

namespace CodingAgent.Pipeline.Models;

[MessagePackObject]
public sealed record QualityGateReport
{
    [Key(0)]
    public required GateResult Compilation { get; init; }

    // Key(1) is retired (was Coverage). Do not reuse to avoid deserialization issues with existing data.

    [Key(2)]
    public GateResult? ExternalCi { get; init; }

    /// <summary>One result per configured quality gate, also for a single gate. Empty when no gate ran.</summary>
    [Key(3)]
    public IReadOnlyList<QgcExecutionResult> QgcResults { get; init; } = [];

    // Key(4) is retired (was SecurityScan). Do not reuse to avoid deserialization issues with existing data.

    [Key(5)]
    public required GateResult Tests { get; init; }

    [Key(6)]
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;

    [IgnoreMember]
    public bool AllPassed => QgcResults.Count > 0
        ? QgcResults.All(r => r.Passed) && (ExternalCi?.Passed ?? true)
        : Compilation.Passed && (Tests?.Passed ?? true)
            && (ExternalCi?.Passed ?? true);
}
