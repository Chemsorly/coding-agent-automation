using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// What a reviewer configuration needs before it is stored. A reviewer without instructions would still run, and cost
/// money, in every matching code review. Pure.
/// </summary>
public static class ReviewerConfigRules
{
    /// <summary>
    /// The first problem with <paramref name="config"/>, or null. Blank means empty or only spaces. Deserialized input
    /// can hold null where the type says it cannot.
    /// </summary>
    public static string? Validate(ReviewerConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(config.DisplayName))
            return "Display Name is required.";
        if (config.Agents is null || config.Agents.Count == 0)
            return "At least one agent is required.";

        for (var i = 0; i < config.Agents.Count; i++)
        {
            var agent = config.Agents[i];
            if (agent is null || string.IsNullOrWhiteSpace(agent.Name))
                return $"Agent #{i + 1}: Name is required.";
            if (string.IsNullOrWhiteSpace(agent.Prompt))
                return $"Agent #{i + 1} ({agent.Name}): Prompt is required.";
        }

        return null;
    }
}
