using Icicle.Editor.Selection;
using Icicle.UI.Icons;

namespace Icicle.Editor.Hierarchy;

/// <summary>Fold indicator state for one row of the Hierarchy tree.</summary>
public enum HierarchyFold
{
    None,
    Open,
    Closed,
}

/// <summary>One flattened visible row of the Hierarchy tree.</summary>
public sealed record HierarchyRow(
    ulong Entity,
    string? SceneId,
    string Key,
    int Depth,
    IconName Icon,
    HierarchyFold Fold,
    bool Context,
    bool Instance = false,
    bool Derived = false,
    bool HasOverrides = false);

/// <summary>Pure Hierarchy tree flattening and <c>t:&lt;Component&gt;</c> / substring filtering.</summary>
public static class HierarchyRows
{
    private static readonly char[] Whitespace = [' ', '\t', '\r', '\n'];

    /// <summary>Returns a component id without its leading namespace segments.</summary>
    public static string ShortName(string component)
    {
        ArgumentNullException.ThrowIfNull(component);
        var dot = component.LastIndexOf('.');
        return dot >= 0 ? component[(dot + 1)..] : component;
    }

    /// <summary>
    /// Whether <paramref name="filter"/> keeps an entity: every plain word must appear in <paramref name="name"/>
    /// (case-insensitive), and every <c>t:&lt;type&gt;</c> word must appear in the short name of one of <paramref name="components"/>.
    /// </summary>
    public static bool Matches(string filter, string name, IReadOnlyList<string> components)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        var words = filter.ToLowerInvariant().Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
        foreach (var word in words)
        {
            if (word.StartsWith("t:", StringComparison.Ordinal))
            {
                var needle = word[2..];
                var found = false;
                for (var i = 0; i < components.Count; i++)
                {
                    if (ShortName(components[i]).Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) return false;
            }
            else if (!name.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Produces the visible rows in hierarchy order. When <paramref name="filter"/> is non-empty,
    /// matching entities and their full ancestor chains are shown unfolded with <see cref="HierarchyRow.Context"/> set on non-matching ancestors.
    /// </summary>
    public static IReadOnlyList<HierarchyRow> Build(
        EntityIndex index,
        Func<string, bool> isOpen,
        string filter,
        ComponentIcons icons)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(isOpen);

        var rows = new List<HierarchyRow>();
        var filtered = !string.IsNullOrWhiteSpace(filter);
        HashSet<ulong>? kept = null;
        if (filtered)
        {
            kept = [];
            foreach (var e in index.Order)
            {
                if (!Matches(filter, index.IdOf(e), index.ComponentsOf(e))) continue;
                for (ulong? a = e; a.HasValue && kept.Add(a.Value); a = index.ParentOf(a.Value)) { }
            }
        }

        void Visit(ulong e, int depth)
        {
            if (kept is not null && !kept.Contains(e)) return;
            var key = index.IdOf(e);
            var comps = index.ComponentsOf(e);
            var children = index.ChildrenOf(e);
            var unfolded = filtered || isOpen(key);
            var fold = filtered || children.Length == 0
                ? HierarchyFold.None
                : unfolded ? HierarchyFold.Open : HierarchyFold.Closed;
            rows.Add(new HierarchyRow(
                Entity: e,
                SceneId: index.SceneIdOf(e),
                Key: key,
                Depth: depth,
                Icon: icons.OfEntity(comps),
                Fold: fold,
                Context: filtered && !Matches(filter, key, comps),
                Instance: comps.Contains("icicle.SceneInstance", StringComparer.Ordinal),
                Derived: index.Promoted(e) != e,
                HasOverrides: comps.Contains("icicle.SceneOverrides", StringComparer.Ordinal)));
            if (!unfolded) return;
            foreach (var c in children) Visit(c, depth + 1);
        }

        foreach (var e in index.Order)
        {
            if (!index.ParentOf(e).HasValue) Visit(e, 0);
        }
        return rows;
    }
}
