using CodingAgent.Pipeline.Models;

namespace CodingAgent.Infrastructure.Persistence.Entities;

/// <summary>
/// Provider configuration (issue, repository, agent, pipeline, brain). Maps to the "ProviderConfigs" table.
/// </summary>
public class ProviderConfigEntity
{
    public Guid Id { get; set; }
    public ProviderKind Kind { get; set; }
    public string DisplayName { get; set; } = "";
    public string ProviderType { get; set; } = "";
    public bool Enabled { get; set; }

    /// <summary>
    /// The project that owns the connection; null for a global one. The only record of it: the JSON never holds it. No
    /// foreign key, so a connection can name a project that is gone; nobody can use it then.
    /// </summary>
    public Guid? ProjectId { get; set; }

    /// <summary>JSONB string: provider-specific configuration fields.</summary>
    public string? Configuration { get; set; }

    /// <summary>Concurrency token mapped to PostgreSQL xmin system column.</summary>
    public uint RowVersion { get; set; }
}
