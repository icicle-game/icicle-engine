using System.Text.Json.Nodes;
using Icicle.UI.Icons;

namespace Icicle.Editor;

/// <summary>The icons that the Components of an App bring with their schemas.</summary>
public sealed class ComponentIcons
{
    private readonly Dictionary<string, (IconName Icon, double Rank)> _looks = new(StringComparer.Ordinal);

    /// <param name="components">The <c>components</c> that <c>registry.schema</c> answers; without them no Component has an icon of its own.</param>
    public ComponentIcons(JsonObject? components = null)
    {
        foreach (var (id, schema) in components ?? [])
        {
            if (schema?["x-icicle"] is JsonObject meta && JsonNodeHelpers.TryGetString(meta["icon"], out var name) && IconCatalog.TryParse(name, out var icon))
                _looks[id] = (icon, JsonNodeHelpers.TryGetDouble(meta["iconRank"], out var rank) ? rank : 0);
        }
    }

    public IconName Of(string component) => _looks.TryGetValue(component, out var look) ? look.Icon : IconName.Component;

    /// <summary>The icon of the one of <paramref name="components"/> that says most about what their Entity is, the first by id among equals, or <see cref="IconName.Entity"/>.</summary>
    public IconName OfEntity(IReadOnlyCollection<string> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        var (best, icon, highest) = (string.Empty, IconName.Entity, 0.0);
        foreach (var id in components)
        {
            if (_looks.TryGetValue(id, out var look) && (look.Rank > highest || (look.Rank == highest && string.CompareOrdinal(id, best) < 0)))
                (best, icon, highest) = (id, look.Icon, look.Rank);
        }
        return icon;
    }
}
