namespace CodingAgent.Pipeline.Models;

/// <summary>Limits a review pass to the changes in <see cref="AgentWorkspacePaths.DeltaDiffFilePath"/>.</summary>
public sealed record ReviewScope(string ReviewedTreeSha);
