using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Api.Dispatch;

/// <summary>Spec 061 S9: what the credential views read to know which credentials are in use.</summary>
internal sealed record CredentialPageSources(
    CredentialPauseStore Pauses,
    IAgentProfileStore Profiles,
    AgentRoutingStore Routing,
    IProjectStore Projects,
    JobTemplateStore Templates);
