using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.Components.Connections;

/// <summary>A connection that can be chosen for a project or a repository.</summary>
/// <param name="IsProjects">The project owns it; otherwise it is global.</param>
public sealed record ConnectionOption(string Id, string Name, bool IsProjects)
{
    public static ConnectionOption Of(ProviderConfig connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return new ConnectionOption(connection.Id, connection.DisplayName, connection.OwnerProjectId is not null);
    }
}

/// <summary>
/// The options of every select that chooses a connection (spec 062 D20): "Global brains" with every global one the user may
/// choose, then "Project brains" with those this project owns. Whoever uses no projects gets one plain list.
/// </summary>
public static class ConnectionOptions
{
    /// <param name="noun">What the group holds, in the plural: "brains", "CI connections".</param>
    public static RenderFragment Render(IEnumerable<ConnectionOption> options, string noun, bool grouped)
    {
        ArgumentNullException.ThrowIfNull(options);
        return builder =>
        {
            var sorted = options.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (!grouped)
            {
                RenderOptions(builder, sorted);
                return;
            }
            foreach (var (label, isProjects) in new[] { ($"Global {noun}", false), ($"Project {noun}", true) })
            {
                var group = sorted.Where(o => o.IsProjects == isProjects).ToList();
                if (group.Count == 0) continue;
                builder.OpenElement(0, "optgroup");
                builder.AddAttribute(1, "label", label);
                RenderOptions(builder, group);
                builder.CloseElement();
            }
        };
    }

    private static void RenderOptions(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder, List<ConnectionOption> options)
    {
        foreach (var option in options)
        {
            builder.OpenElement(2, "option");
            builder.SetKey(option.Id);
            builder.AddAttribute(3, "value", option.Id);
            builder.AddContent(4, option.Name);
            builder.CloseElement();
        }
    }
}
