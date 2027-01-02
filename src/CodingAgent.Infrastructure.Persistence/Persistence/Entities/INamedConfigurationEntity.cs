namespace CodingAgent.Infrastructure.Persistence.Entities;

/// <summary>
/// A named configuration row stored as JSONB with an ID, a name and a JSON payload.
/// </summary>
public interface INamedConfigurationEntity
{
    Guid Id { get; set; }
    string Name { get; set; }
    string? Configuration { get; set; }
}
