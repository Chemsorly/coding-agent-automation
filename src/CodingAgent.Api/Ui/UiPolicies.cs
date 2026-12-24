using CodingAgent.Contracts.Auth;
using CodingAgent.Infrastructure.Common.Auth;
using Microsoft.AspNetCore.Authorization;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Authorization policies of the UI surface (<c>/api/ui/**</c>, spec 051 D3). Each accepts only the
/// user token, never an API key, and checks the grant the token carries. Project-level checks are
/// not policies: handlers call <see cref="IUserAccess"/> with the project of the stored object.
/// </summary>
public static class UiPolicies
{
    public const string AnyAccess = "Ui.AnyAccess";
    public const string AnyOperator = "Ui.AnyOperator";
    public const string GlobalRead = "Ui.GlobalRead";
    public const string GlobalOperate = "Ui.GlobalOperate";
    public const string Admin = "Ui.Admin";

    /// <summary>Global admin or a project admin (#3577); the handler checks admin on the project it acts on.</summary>
    public const string AnyAdmin = "Ui.AnyAdmin";

    /// <summary>
    /// The UI hub (spec 051 D7): any role, with an HTTP token or the session-long hub token. Every other UI policy
    /// refuses the hub token, so a leaked one is no HTTP credential.
    /// </summary>
    public const string Hub = "Ui.Hub";

    /// <summary>
    /// The read-only MCP server (#4982): any role, with a token marked <c>use=mcp</c> only. No other UI policy accepts that
    /// token, so whoever holds one reads what the tools answer and nothing else.
    /// </summary>
    public const string Mcp = "Ui.Mcp";

    /// <summary>Every UI policy with the requirement it checks.</summary>
    public static IReadOnlyDictionary<string, AccessPolicyKind> All { get; } = new Dictionary<string, AccessPolicyKind>
    {
        [AnyAccess] = AccessPolicyKind.AnyAccess,
        [AnyOperator] = AccessPolicyKind.AnyOperator,
        [GlobalRead] = AccessPolicyKind.GlobalRead,
        [GlobalOperate] = AccessPolicyKind.GlobalOperate,
        [Admin] = AccessPolicyKind.Admin,
        [AnyAdmin] = AccessPolicyKind.AnyAdmin,
        [Hub] = AccessPolicyKind.AnyAccess,
        [Mcp] = AccessPolicyKind.AnyAccess,
    };

    internal static void Register(AuthorizationBuilder builder)
    {
        foreach (var (name, kind) in All)
            Add(builder, name, new UiAccessRequirement(kind, AcceptedUses(name)));
    }

    /// <summary>The token uses a policy accepts; null is an HTTP token, which carries none.</summary>
    private static string?[] AcceptedUses(string policy) => policy switch
    {
        Hub => [null, UserTokenClaimTypes.HubUse],
        Mcp => [UserTokenClaimTypes.McpUse],
        _ => [null],
    };

    private static void Add(AuthorizationBuilder builder, string name, UiAccessRequirement requirement)
    {
        builder.AddPolicy(name, policy => policy
            .AddAuthenticationSchemes(UserTokens.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .AddRequirements(requirement));
    }
}

/// <param name="AcceptedUses">
/// The token uses (<c>use</c> claim) that satisfy it; null stands for an HTTP token, which carries none. A token with any
/// other use is refused, also one this version does not know.
/// </param>
public sealed record UiAccessRequirement(AccessPolicyKind Kind, IReadOnlyList<string?> AcceptedUses) : IAuthorizationRequirement;

/// <summary>Checks a <see cref="UiAccessRequirement"/> against the grant in the user token.</summary>
public sealed class UiAccessAuthorizationHandler : AuthorizationHandler<UiAccessRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, UiAccessRequirement requirement)
    {
        var use = context.User.FindFirst(UserTokenClaimTypes.Use)?.Value;
        if (requirement.AcceptedUses.Contains(use)
            && AccessPolicyRules.IsSatisfied(AccessGrantClaims.FromClaims(context.User.Claims), requirement.Kind))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
