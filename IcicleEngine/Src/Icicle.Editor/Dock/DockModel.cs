using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Editor.Dock;

public enum DockAxis
{
    Row,
    Column,
}

public enum DockSide
{
    Left,
    Right,
    Top,
    Bottom,
}

public enum DockZone
{
    Left,
    Right,
    Top,
    Bottom,
    Center,
}

public enum LayoutPreset
{
    Default,
    Animate,
    Vfx,
}

public enum LayoutBaseKind
{
    Preset,
    Named,
}

public static class LayoutPresetExtensions
{
    public static readonly ImmutableArray<LayoutPreset> All =
        [LayoutPreset.Default, LayoutPreset.Animate, LayoutPreset.Vfx];

    public static readonly ImmutableArray<string> AllIds = ["default", "animate", "vfx"];

    public static string ToId(this LayoutPreset preset) => preset switch
    {
        LayoutPreset.Default => "default",
        LayoutPreset.Animate => "animate",
        LayoutPreset.Vfx => "vfx",
        _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, null),
    };

    public static string ToTitleKey(this LayoutPreset preset) => preset switch
    {
        LayoutPreset.Default => "layoutDefault",
        LayoutPreset.Animate => "layoutAnimate",
        LayoutPreset.Vfx => "layoutVfx",
        _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, null),
    };

    public static bool TryParseId(string? id, out LayoutPreset preset)
    {
        switch (id)
        {
            case "default":
                preset = LayoutPreset.Default;
                return true;
            case "animate":
                preset = LayoutPreset.Animate;
                return true;
            case "vfx":
                preset = LayoutPreset.Vfx;
                return true;
            default:
                preset = default;
                return false;
        }
    }
}

/// <summary>Base node in a dock tree: either a <see cref="DockGroup"/> or a <see cref="DockSplit"/>.</summary>
public abstract record DockNode(double Size);

/// <summary>Panel group rendered as a single island containing tabbed panels.</summary>
public sealed record DockGroup(
    string Id,
    ImmutableArray<string> Panels,
    string Active,
    double Size = 0.0) : DockNode(Size);

/// <summary>Horizontal (<see cref="DockAxis.Row"/>) or vertical (<see cref="DockAxis.Column"/>) split node.</summary>
public sealed record DockSplit(
    DockAxis Axis,
    ImmutableArray<DockNode> Children,
    double Size = 0.0) : DockNode(Size);

/// <summary>Root dock layout tree and optional maximized group id.</summary>
public sealed record DockLayout(DockNode Root, string? Maximized = null);

/// <summary>Destination when moving a panel inside the dock.</summary>
public abstract record DockTarget;

/// <summary>Insert before <see cref="Index"/> in <see cref="Group"/>'s tab strip.</summary>
public sealed record DockTabsTarget(string Group, int Index) : DockTarget;

/// <summary>Create a new group of <see cref="Size"/> on <see cref="Side"/> of <see cref="Group"/> (which spans <see cref="Span"/>).</summary>
public sealed record DockSplitTarget(string Group, DockSide Side, double Size, double Span) : DockTarget;

/// <summary>Create a new group of <see cref="Size"/> along an outer edge of the entire dock.</summary>
public sealed record DockEdgeTarget(DockSide Side, double Size) : DockTarget;

/// <summary>Logical-pixel rectangle used for dock drop-zone computation and previews.</summary>
public readonly record struct DockRect(double X, double Y, double Width, double Height);

/// <summary>Identifies the preset or user named layout a dock layout was applied from.</summary>
public sealed record LayoutBase(LayoutBaseKind Kind, string Id);

/// <summary>Applied layout metadata persisted beside the dock tree in <c>layout.toml</c>.</summary>
public sealed record AppliedLayout(LayoutBase Base, bool Modified);

/// <summary>Pure dock layout tree model, preset builder, drop-zone math, and TOML v3 codec.</summary>
public static class DockModel
{
    public const string FlexPanel = PanelIds.Viewport;
    public const double Gap = 4.0;
    public const double EdgeBand = 24.0;
    public const double KeyStep = 8.0;
    public const int LayoutVersion = 3;

    public static readonly AppliedLayout DefaultApplied =
        new(new LayoutBase(LayoutBaseKind.Preset, "default"), Modified: false);

    private const double HomeLeftSize = 260.0;
    private const double HomeRightSize = 320.0;
    private const double HomeBottomSize = 216.0;

    /// <summary>Builds one of the three built-in layout presets sized for <paramref name="width"/> × <paramref name="dockHeight"/>.</summary>
    public static DockLayout PresetLayout(LayoutPreset preset, double width, double dockHeight)
    {
        var (bottomPanels, minH, shareH, maxH) = preset switch
        {
            LayoutPreset.Default => (ImmutableArray.Create("assets", "console"), 180.0, 0.26, 320.0),
            LayoutPreset.Animate => (ImmutableArray.Create("timeline", "anim-graph", "assets", "console"), 240.0, 0.34, 400.0),
            LayoutPreset.Vfx => (ImmutableArray.Create("vfx-graph", "assets", "console"), 280.0, 0.45, 640.0),
            _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, null),
        };

        var leftGroup = MakeGroup("hierarchy", ["hierarchy"], By4(Math.Clamp(0.1625 * width, 240.0, 300.0)));
        var centerTop = MakeGroup("viewport", ["viewport", "game"], 0.0);
        var centerBottom = MakeGroup(bottomPanels[0], bottomPanels, By4(Math.Clamp(shareH * dockHeight, minH, maxH)));
        var rightGroup = MakeGroup("inspector", ["inspector"], By4(Math.Clamp(0.2 * width, 300.0, 380.0)));

        var root = new DockSplit(
            DockAxis.Row,
            [
                leftGroup,
                new DockSplit(DockAxis.Column, [centerTop, centerBottom], 0.0),
                rightGroup,
            ],
            0.0);

        return new DockLayout(root, Maximized: null);
    }

    /// <summary>Lists all groups in tree order (left-to-right, top-to-bottom).</summary>
    public static ImmutableArray<DockGroup> GroupsOf(DockNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var builder = ImmutableArray.CreateBuilder<DockGroup>();
        CollectGroups(node, builder);
        return builder.ToImmutable();
    }

    /// <summary>Returns the group containing <paramref name="panel"/>, or <see langword="null"/>.</summary>
    public static DockGroup? GroupOf(DockLayout layout, string panel)
    {
        ArgumentNullException.ThrowIfNull(layout);
        foreach (var g in GroupsOf(layout.Root))
        {
            if (g.Panels.Contains(panel, StringComparer.Ordinal))
                return g;
        }
        return null;
    }

    /// <summary>Whether <paramref name="node"/> flexes among <paramref name="siblings"/> (holds <see cref="FlexPanel"/>, else last).</summary>
    public static bool Flexes(DockNode node, IReadOnlyList<DockNode> siblings)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(siblings);
        if (siblings.Count == 0) return false;

        DockNode? holder = null;
        foreach (var sibling in siblings)
        {
            if (ContainsFlexPanel(sibling))
            {
                holder = sibling;
                break;
            }
        }
        return ReferenceEquals(node, holder ?? siblings[^1]);
    }

    public static DockLayout Activate(DockLayout layout, string panel) =>
        WithRoot(layout, MapGroups(layout.Root, g =>
            g.Panels.Contains(panel, StringComparer.Ordinal) ? g with { Active = panel } : g));

    public static DockLayout ClosePanel(DockLayout layout, string panel) =>
        WithRoot(layout, MapGroups(layout.Root, g => CloseIn(g, panel)));

    public static DockLayout MovePanel(DockLayout layout, string panel, DockTarget to)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(to);
        var from = GroupOf(layout, panel);
        if (from is null) return layout;

        if (to is DockTabsTarget tabs)
        {
            return WithRoot(layout, MapGroups(layout.Root, g =>
            {
                if (!string.Equals(g.Id, tabs.Group, StringComparison.Ordinal))
                    return CloseIn(g, panel);

                var remaining = g.Panels.RemoveAll(p => string.Equals(p, panel, StringComparison.Ordinal));
                var origIndex = g.Panels.IndexOf(panel, 0, StringComparer.Ordinal);
                var shift = ReferenceEquals(from, g) && origIndex >= 0 && origIndex < tabs.Index ? 1 : 0;
                var insertAt = Math.Clamp(tabs.Index - shift, 0, remaining.Length);
                return g with { Panels = remaining.Insert(insertAt, panel), Active = panel };
            }));
        }

        if (to is DockSplitTarget split && string.Equals(from.Id, split.Group, StringComparison.Ordinal) && from.Panels.Length == 1)
            return layout;

        var side = to is DockSplitTarget st ? st.Side : ((DockEdgeTarget)to).Side;
        var size = to is DockSplitTarget st2 ? st2.Size : ((DockEdgeTarget)to).Size;
        var added = MakeGroup(FreshId(layout, panel), [panel], size);
        var axis = AxisOf(side);
        var without = ClosePanel(layout, panel);

        if (to is DockEdgeTarget)
        {
            DockNode[] children = IsFirst(side) ? [added, without.Root] : [without.Root, added];
            return WithRoot(without, new DockSplit(axis, Flatten(axis, children), 0.0));
        }

        var splitTarget = (DockSplitTarget)to;
        return WithRoot(without, MapGroups(without.Root, g =>
        {
            if (!string.Equals(g.Id, splitTarget.Group, StringComparison.Ordinal)) return g;
            var rest = g with { Size = Math.Max(0.0, splitTarget.Span - splitTarget.Size - Gap) };
            ImmutableArray<DockNode> pair = IsFirst(side) ? [added, rest] : [rest, added];
            return new DockSplit(axis, pair, g.Size);
        }));
    }

    /// <summary>Moves splitter after child <paramref name="boundary"/> by <paramref name="delta"/> respecting <paramref name="mins"/>.</summary>
    public static double[] DragBoundary(
        IReadOnlyList<double> sizes,
        IReadOnlyList<double> mins,
        int boundary,
        double delta)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        ArgumentNullException.ThrowIfNull(mins);
        var a = boundary >= 0 && boundary < sizes.Count ? sizes[boundary] : 0.0;
        var b = boundary + 1 >= 0 && boundary + 1 < sizes.Count ? sizes[boundary + 1] : 0.0;
        var minA = boundary >= 0 && boundary < mins.Count ? mins[boundary] : 0.0;
        var minB = boundary + 1 >= 0 && boundary + 1 < mins.Count ? mins[boundary + 1] : 0.0;
        var d = Math.Clamp(delta, minA - a, b - minB);

        var result = new double[sizes.Count];
        for (var i = 0; i < sizes.Count; i++)
        {
            result[i] = i == boundary ? a + d
                : i == boundary + 1 ? b - d
                : sizes[i];
        }
        return result;
    }

    /// <summary>Sets child pixel sizes for the split reached by <paramref name="path"/> of child indices from root.</summary>
    public static DockLayout SetSizes(DockLayout layout, IReadOnlyList<int> path, IReadOnlyList<double> sizes)
    {
        ArgumentNullException.ThrowIfNull(layout);
        DockNode Rewrite(DockNode node, int depth)
        {
            if (node is DockGroup) return node;
            var split = (DockSplit)node;
            if (depth == path.Count)
            {
                var updated = ImmutableArray.CreateBuilder<DockNode>(split.Children.Length);
                for (var i = 0; i < split.Children.Length; i++)
                {
                    var child = split.Children[i];
                    var nextSize = i < sizes.Count ? sizes[i] : child.Size;
                    updated.Add(WithSize(child, nextSize));
                }
                return split with { Children = updated.MoveToImmutable() };
            }
            var targetIdx = path[depth];
            var nextChildren = ImmutableArray.CreateBuilder<DockNode>(split.Children.Length);
            for (var i = 0; i < split.Children.Length; i++)
                nextChildren.Add(i == targetIdx ? Rewrite(split.Children[i], depth + 1) : split.Children[i]);
            return split with { Children = nextChildren.MoveToImmutable() };
        }
        return layout with { Root = Rewrite(layout.Root, 0) };
    }

    /// <summary>Opens <paramref name="panel"/> (activating it if already present, else placing it at its home region).</summary>
    public static DockLayout OpenPanel(DockLayout layout, string panel, Func<string, PanelHome> homeOf)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(homeOf);
        if (GroupOf(layout, panel) is not null)
            return Activate(layout, panel);

        var home = homeOf(panel);
        var groups = GroupsOf(layout.Root);
        DockGroup? there = null;
        foreach (var g in groups)
        {
            if (g.Panels.Any(p => homeOf(p) == home))
            {
                there = g;
                break;
            }
        }

        var viewport = GroupOf(layout, FlexPanel)
            ?? throw new InvalidOperationException($"Layout does not contain required panel \"{FlexPanel}\".");

        DockTarget target = there is not null
            ? new DockTabsTarget(there.Id, there.Panels.Length)
            : home switch
            {
                PanelHome.Center => new DockTabsTarget(viewport.Id, viewport.Panels.Length),
                PanelHome.Bottom => new DockSplitTarget(viewport.Id, DockSide.Bottom, HomeBottomSize, 0.0),
                PanelHome.Left => new DockEdgeTarget(DockSide.Left, HomeLeftSize),
                PanelHome.Right => new DockEdgeTarget(DockSide.Right, HomeRightSize),
                _ => new DockTabsTarget(viewport.Id, viewport.Panels.Length),
            };

        var placed = WithRoot(layout, MapGroups(layout.Root, g =>
            ReferenceEquals(g, viewport) ? g with { Panels = g.Panels.Add(panel) } : g));
        return MovePanel(placed, panel, target);
    }

    public static DockLayout ToggleMaximize(DockLayout layout, string groupId)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var next = string.Equals(layout.Maximized, groupId, StringComparison.Ordinal) ? null : groupId;
        return layout with { Maximized = next };
    }

    /// <summary>Converts <paramref name="layout"/> into its v3 TOML/JSON document table.</summary>
    public static JsonObject ToDoc(DockLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var doc = new JsonObject
        {
            ["version"] = LayoutVersion,
        };
        if (layout.Maximized is not null)
            doc["maximized"] = layout.Maximized;
        doc["root"] = NodeToDoc(layout.Root);
        return doc;
    }

    /// <summary>Serializes <paramref name="layout"/> and <paramref name="applied"/> metadata as TOML v3.</summary>
    public static string ToToml(DockLayout layout, AppliedLayout? applied = null)
    {
        var meta = applied ?? DefaultApplied;
        var doc = ToDoc(layout);
        doc["base"] = new JsonObject
        {
            ["kind"] = meta.Base.Kind == LayoutBaseKind.Preset ? "preset" : "named",
            ["id"] = meta.Base.Id,
        };
        doc["modified"] = meta.Modified;
        return TomlCodec.Emit(doc);
    }

    /// <summary>Reads the applied-layout metadata from <c>layout.toml</c>; unknown presets read as modified Default.</summary>
    public static AppliedLayout ParseApplied(string text)
    {
        var doc = TryParseToml(text);
        if (doc is null) return DefaultApplied;
        if (doc["base"] is not JsonObject baseObj)
            return DefaultApplied;

        var kindStr = JsonNodeHelpers.TryGetString(baseObj["kind"], out var k) ? k : string.Empty;
        var id = JsonNodeHelpers.TryGetString(baseObj["id"], out var i) ? i : string.Empty;

        var known = kindStr switch
        {
            "preset" => LayoutPresetExtensions.TryParseId(id, out _),
            "named" => id.Length > 0,
            _ => false,
        };
        if (!known)
            return DefaultApplied with { Modified = true };

        var modified = JsonNodeHelpers.TryGetBool(doc["modified"], out var m) && m;
        var kind = kindStr == "preset" ? LayoutBaseKind.Preset : LayoutBaseKind.Named;
        return new AppliedLayout(new LayoutBase(kind, id), modified);
    }

    /// <summary>
    /// Parses a v3 <c>layout.toml</c>, dropping panels unknown to <paramref name="isKnown"/>. Throws
    /// <see cref="TomlSyntaxError"/> for bad TOML and <see cref="InvalidDataException"/> saying why an unusable layout was rejected.
    /// </summary>
    public static DockLayout ParseLayout(string text, Func<string, bool> isKnown) =>
        FromDoc(TomlCodec.Parse(text), isKnown, out var why) ?? throw new InvalidDataException(why);

    /// <summary>Reads a v3 layout table, returning <see langword="null"/> when unusable, with <paramref name="why"/> saying why.</summary>
    public static DockLayout? FromDoc(JsonObject doc, Func<string, bool> isKnown, out string? why)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(isKnown);
        if (!JsonNodeHelpers.TryGetInt64(doc["version"], out var version))
        {
            why = string.Create(CultureInfo.InvariantCulture, $"It has no layout version; this Editor reads version {LayoutVersion}.");
            return null;
        }
        if (version != LayoutVersion)
        {
            why = string.Create(CultureInfo.InvariantCulture, $"Its layout version is {version}; this Editor reads version {LayoutVersion}.");
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);

        DockNode? ReadNode(JsonNode? node)
        {
            if (node is not JsonObject obj) return null;
            var size = JsonNodeHelpers.TryGetDouble(obj["size"], out var s) && double.IsFinite(s) && s >= 0.0 ? s : 0.0;
            if (!JsonNodeHelpers.TryGetString(obj["kind"], out var kind)) return null;

            if (kind == "group" &&
                JsonNodeHelpers.TryGetString(obj["id"], out var id) &&
                obj["panels"] is JsonArray panelsArr)
            {
                var panels = ImmutableArray.CreateBuilder<string>();
                foreach (var item in panelsArr)
                {
                    if (JsonNodeHelpers.TryGetString(item, out var panel) && isKnown(panel) && seen.Add(panel))
                        panels.Add(panel);
                }
                if (panels.Count == 0) return null;
                var panelList = panels.ToImmutable();
                var active = JsonNodeHelpers.TryGetString(obj["active"], out var act) &&
                    panelList.Contains(act, StringComparer.Ordinal)
                    ? act
                    : panelList[0];
                return new DockGroup(id, panelList, active, size);
            }

            if (kind == "split" &&
                JsonNodeHelpers.TryGetString(obj["axis"], out var axisStr) &&
                axisStr is "row" or "column" &&
                obj["children"] is JsonArray childrenArr)
            {
                var children = ImmutableArray.CreateBuilder<DockNode>();
                foreach (var item in childrenArr)
                {
                    var child = ReadNode(item);
                    if (child is not null) children.Add(child);
                }
                if (children.Count == 0) return null;
                if (children.Count == 1) return WithSize(children[0], size);
                var axis = axisStr == "row" ? DockAxis.Row : DockAxis.Column;
                return new DockSplit(axis, children.ToImmutable(), size);
            }

            return null;
        }

        var root = ReadNode(doc["root"]);
        if (root is null)
        {
            why = "Its root is not a group or split that holds a known panel.";
            return null;
        }
        if (!seen.Contains(FlexPanel))
        {
            why = $"It has no \"{FlexPanel}\" panel.";
            return null;
        }

        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in GroupsOf(root))
        {
            if (!groupIds.Add(g.Id))
            {
                why = $"Group \"{g.Id}\" appears twice.";
                return null;
            }
        }

        string? maximized = null;
        if (JsonNodeHelpers.TryGetString(doc["maximized"], out var maxId) && groupIds.Contains(maxId))
            maximized = maxId;

        why = null;
        return new DockLayout(root, maximized);
    }

    /// <summary>Computes which of the 5 drop zones contains point <c>(x, y)</c> inside <paramref name="rect"/>.</summary>
    public static DockZone DropZoneAt(DockRect rect, double x, double y)
    {
        var bandX = Math.Clamp(rect.Width / 4.0, 40.0, 120.0);
        var bandY = Math.Clamp(rect.Height / 4.0, 40.0, 120.0);

        var bestSide = DockZone.Left;
        var bestDepth = (x - rect.X) / bandX;

        var rightDepth = (rect.X + rect.Width - x) / bandX;
        if (rightDepth < bestDepth) { bestDepth = rightDepth; bestSide = DockZone.Right; }

        var topDepth = (y - rect.Y) / bandY;
        if (topDepth < bestDepth) { bestDepth = topDepth; bestSide = DockZone.Top; }

        var bottomDepth = (rect.Y + rect.Height - y) / bandY;
        if (bottomDepth < bestDepth) { bestDepth = bottomDepth; bestSide = DockZone.Bottom; }

        return bestDepth < 1.0 ? bestSide : DockZone.Center;
    }

    /// <summary>Size taken by a new group on a side of an island: half minus <paramref name="gap"/>.</summary>
    public static double HalfOf(double span, double gap = Gap) => Math.Floor((span - gap) / 2.0);

    /// <summary>Preview rectangle covered when dropping into <paramref name="zone"/> of <paramref name="rect"/>.</summary>
    public static DockRect ZonePreview(DockRect rect, DockZone zone, double gap = Gap)
    {
        if (zone == DockZone.Center) return rect;
        var isRow = zone is DockZone.Left or DockZone.Right;
        var size = HalfOf(isRow ? rect.Width : rect.Height, gap);
        return new DockRect(
            X: zone == DockZone.Right ? rect.X + rect.Width - size : rect.X,
            Y: zone == DockZone.Bottom ? rect.Y + rect.Height - size : rect.Y,
            Width: isRow ? size : rect.Width,
            Height: isRow ? rect.Height : size);
    }

    private static JsonObject NodeToDoc(DockNode node)
    {
        if (node is DockGroup g)
        {
            return new JsonObject
            {
                ["kind"] = "group",
                ["id"] = g.Id,
                ["panels"] = JsonUtil.StringArray(g.Panels),
                ["active"] = g.Active,
                ["size"] = g.Size,
            };
        }

        var split = (DockSplit)node;
        var children = new JsonArray();
        foreach (var child in split.Children)
            children.Add((JsonNode?)NodeToDoc(child));

        return new JsonObject
        {
            ["kind"] = "split",
            ["axis"] = split.Axis == DockAxis.Row ? "row" : "column",
            ["children"] = children,
            ["size"] = split.Size,
        };
    }

    private static JsonObject? TryParseToml(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try { return TomlCodec.Parse(text); }
        catch (TomlSyntaxError) { return null; }
    }

    private static double By4(double v) => Math.Round(v / 4.0, MidpointRounding.AwayFromZero) * 4.0;

    private static DockGroup MakeGroup(string id, ImmutableArray<string> panels, double size) =>
        new(id, panels, panels[0], size);

    private static DockAxis AxisOf(DockSide side) =>
        side is DockSide.Left or DockSide.Right ? DockAxis.Row : DockAxis.Column;

    private static bool IsFirst(DockSide side) =>
        side is DockSide.Left or DockSide.Top;

    private static DockNode WithSize(DockNode node, double size) => node switch
    {
        DockGroup g => g with { Size = size },
        DockSplit s => s with { Size = size },
        _ => node,
    };

    private static void CollectGroups(DockNode node, ImmutableArray<DockGroup>.Builder builder)
    {
        if (node is DockGroup g)
        {
            builder.Add(g);
            return;
        }
        foreach (var child in ((DockSplit)node).Children)
            CollectGroups(child, builder);
    }

    private static bool ContainsFlexPanel(DockNode node)
    {
        if (node is DockGroup g)
            return g.Panels.Contains(FlexPanel, StringComparer.Ordinal);
        foreach (var child in ((DockSplit)node).Children)
        {
            if (ContainsFlexPanel(child)) return true;
        }
        return false;
    }

    private static DockNode? MapGroups(DockNode node, Func<DockGroup, DockNode?> transform)
    {
        if (node is DockGroup g) return transform(g);
        var split = (DockSplit)node;
        var mapped = new List<DockNode>(split.Children.Length);
        foreach (var child in split.Children)
        {
            var next = MapGroups(child, transform);
            if (next is not null) mapped.Add(next);
        }
        if (mapped.Count == 0) return null;
        if (mapped.Count == 1) return WithSize(mapped[0], split.Size);

        var flat = ImmutableArray.CreateBuilder<DockNode>(mapped.Count);
        foreach (var child in mapped)
        {
            if (child is DockSplit childSplit &&
                childSplit.Axis == split.Axis &&
                !ContainsByReference(split.Children, child))
            {
                flat.AddRange(childSplit.Children);
            }
            else
            {
                flat.Add(child);
            }
        }
        return split with { Children = flat.ToImmutable() };
    }

    private static bool ContainsByReference(ImmutableArray<DockNode> list, DockNode target)
    {
        foreach (var item in list)
        {
            if (ReferenceEquals(item, target)) return true;
        }
        return false;
    }

    private static DockLayout WithRoot(DockLayout layout, DockNode? root)
    {
        if (root is null) return layout;
        string? maximized = null;
        if (layout.Maximized is not null)
        {
            foreach (var g in GroupsOf(root))
            {
                if (string.Equals(g.Id, layout.Maximized, StringComparison.Ordinal))
                {
                    maximized = layout.Maximized;
                    break;
                }
            }
        }
        return new DockLayout(root, maximized);
    }

    private static DockGroup? CloseIn(DockGroup group, string panel)
    {
        var idx = group.Panels.IndexOf(panel, 0, StringComparer.Ordinal);
        if (idx < 0) return group;
        var nextPanels = group.Panels.RemoveAt(idx);
        if (nextPanels.IsEmpty) return null;
        var active = string.Equals(group.Active, panel, StringComparison.Ordinal)
            ? nextPanels[Math.Min(idx, nextPanels.Length - 1)]
            : group.Active;
        return group with { Panels = nextPanels, Active = active };
    }

    private static ImmutableArray<DockNode> Flatten(DockAxis axis, ReadOnlySpan<DockNode> children)
    {
        var builder = ImmutableArray.CreateBuilder<DockNode>(children.Length);
        foreach (var child in children)
        {
            if (child is DockSplit s && s.Axis == axis)
                builder.AddRange(s.Children);
            else
                builder.Add(child);
        }
        return builder.ToImmutable();
    }

    private static string FreshId(DockLayout layout, string panel)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in GroupsOf(layout.Root)) ids.Add(g.Id);
        var id = panel;
        for (var n = 2; ids.Contains(id); n++)
            id = string.Create(CultureInfo.InvariantCulture, $"{panel}-{n}");
        return id;
    }
}
