using Bunit;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.UnitTests.TestUtilities;

/// <summary>What the editable secret rows of a rendered component show, row by row (issue #4991).</summary>
public static class SecretRowQueries
{
    public const string InvalidKeyMessage =
        "Key must start with a letter or underscore and contain only letters, digits and underscores.";

    public static string[] SecretKeys<TComponent>(this IRenderedComponent<TComponent> cut)
        where TComponent : IComponent =>
        cut.FindAll("input.secret-key-input").Select(i => i.GetAttribute("value") ?? "").ToArray();

    public static string[] SecretValueTypes<TComponent>(this IRenderedComponent<TComponent> cut)
        where TComponent : IComponent =>
        cut.FindAll("input.secret-value-input").Select(i => i.GetAttribute("type") ?? "").ToArray();

    public static string[] SecretValues<TComponent>(this IRenderedComponent<TComponent> cut)
        where TComponent : IComponent =>
        cut.FindAll("input.secret-value-input").Select(i => i.GetAttribute("value") ?? "").ToArray();

    /// <summary>The error below each row, or an empty string for a row without one.</summary>
    public static string[] SecretRowErrors<TComponent>(this IRenderedComponent<TComponent> cut)
        where TComponent : IComponent =>
        cut.FindAll(".secret-row")
            .Select(row => row.NextElementSibling is { } next && next.ClassList.Contains("secret-validation-error")
                ? next.TextContent
                : "")
            .ToArray();
}
