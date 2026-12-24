namespace CodingAgent.Pipeline;

/// <summary>
/// Paths of the read-only MCP server (#4982), shared by the web host, which signs callers in and forwards, and the
/// Pipeline API, which serves the tools.
/// </summary>
public static class McpRoutes
{
    /// <summary>The Streamable HTTP endpoint, on both hosts.</summary>
    public const string Endpoint = "/mcp";

    /// <summary>
    /// The protected resource metadata of <see cref="Endpoint"/> (RFC 9728), on the web host: it tells an MCP client
    /// which identity provider to sign in at.
    /// </summary>
    public const string ResourceMetadata = "/.well-known/oauth-protected-resource" + Endpoint;
}
