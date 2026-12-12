using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>The footer every text the pipeline posts ends with: the model, the cost and what posted it.</summary>
public static class AgentPostFooter
{
    /// <summary>Cost label for a post written while the run is still going.</summary>
    public const string CostSoFarLabel = "Cost so far";

    /// <summary>Cost label for a post written after the run's last agent call.</summary>
    public const string CostLabel = "Cost";

    /// <summary>
    /// <c>---</c>, a line break, then <c>*Model: X · {costLabel}: Y · {suffix}*</c>, leaving out the parts that are unknown.
    /// </summary>
    public static string Format(string? modelName, string costLabel, string? costText, string suffix)
    {
        var modelPart = string.IsNullOrEmpty(modelName) ? "" : $"Model: {modelName} · ";
        var costPart = string.IsNullOrEmpty(costText) ? "" : $"{costLabel}: {costText} · ";
        return $"---{Environment.NewLine}*{modelPart}{costPart}{suffix}*";
    }

    /// <summary>The footer for <paramref name="run"/>: its model and the cost it has reported so far.</summary>
    public static string Format(PipelineRun run, string costLabel, string suffix)
    {
        ArgumentNullException.ThrowIfNull(run);
        return Format(run.ModelName, costLabel, run.ReportedCostText(), suffix);
    }
}
