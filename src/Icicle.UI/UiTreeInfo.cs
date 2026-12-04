using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.UI;

/// <summary>Projected node state flags reported in UI tree inspection output.</summary>
public enum UiNodeState : byte
{
    Hovered,
    Pressed,
    Focused,
    FocusVisible,
    Selected,
    Checked,
    Expanded,
    Disabled,
}

/// <summary>Agent-facing snapshot of one laid-out UI node in window logical pixels.</summary>
public sealed record UiNodeInfo(
    string Id,
    UiRole Role,
    LayoutRect Rect,
    IReadOnlyList<UiNodeState> States,
    UiLayer Layer,
    string? Name = null,
    UiTooltip? Tooltip = null,
    IReadOnlyList<UiNodeInfo>? Children = null)
{
    /// <summary>Converts this node (and any children) into an AOT-safe <see cref="JsonObject"/>.</summary>
    public JsonObject ToJsonObject() => UiTreeInfo.ToJsonObject(this);
}

/// <summary>Projects a laid-out <see cref="UiSurface"/> tree by folding pure layout containers into their parent.</summary>
public static class UiTreeInfo
{
    /// <summary>
    /// Describes the laid-out tree in paint order (Portals after the base tree), collapsing pure layout nodes.
    /// Returns <see langword="null"/> when <paramref name="root"/> is specified and does not exist.
    /// </summary>
    public static IReadOnlyList<UiNodeInfo>? DescribeUiTree(
        UiSurface surface,
        string? root = null,
        int? depth = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        var tree = surface.Tree;
        var input = surface.State;
        var roots = new List<LaidOutUiNode>();
        var childrenMap = new Dictionary<LaidOutUiNode, List<LaidOutUiNode>>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < tree.PaintList.Count; i++)
        {
            var e = tree.PaintList[i];
            if (e.Parent is null)
            {
                roots.Add(e);
            }
            else
            {
                if (!childrenMap.TryGetValue(e.Parent, out var bucket))
                {
                    bucket = [];
                    childrenMap[e.Parent] = bucket;
                }
                bucket.Add(e);
            }
        }

        List<UiNodeInfo> Describe(LaidOutUiNode entry, int remainingDepth)
        {
            List<UiNodeInfo> Below()
            {
                var next = new List<UiNodeInfo>();
                if (!childrenMap.TryGetValue(entry, out var kids))
                {
                    return next;
                }
                var childDepth = IsListed(entry) && remainingDepth != int.MaxValue
                    ? remainingDepth - 1
                    : remainingDepth;
                for (var i = 0; i < kids.Count; i++)
                {
                    next.AddRange(Describe(kids[i], childDepth));
                }
                return next;
            }

            if (!IsListed(entry))
            {
                return Below();
            }

            var n = entry.Node;
            var id = entry.Id;
            var states = new List<UiNodeState>();
            if (input.Hovered.Contains(id)) states.Add(UiNodeState.Hovered);
            if (string.Equals(input.ActiveId, id, StringComparison.Ordinal)) states.Add(UiNodeState.Pressed);
            if (string.Equals(input.FocusedId, id, StringComparison.Ordinal))
            {
                states.Add(UiNodeState.Focused);
                if (input.FocusVisible) states.Add(UiNodeState.FocusVisible);
            }
            if (n.States?.Selected == true) states.Add(UiNodeState.Selected);
            if (n.States?.Checked is UiCheckedState.Checked or UiCheckedState.Mixed) states.Add(UiNodeState.Checked);
            if (n.States?.Expanded == true) states.Add(UiNodeState.Expanded);
            if (n.States?.Disabled == true) states.Add(UiNodeState.Disabled);

            var inner = remainingDepth > 0 ? Below() : [];
            var role = n.Role ?? (n.TextInput is not null ? UiRole.Textbox : n.Image is not null ? UiRole.Image : UiRole.Group);
            return
            [
                new UiNodeInfo(
                    Id: id,
                    Role: role,
                    Rect: entry.Rect,
                    States: states,
                    Layer: entry.Layer,
                    Name: NameOf(entry),
                    Tooltip: n.Tooltip,
                    Children: inner.Count > 0 ? inner : null),
            ];
        }

        var maxDepth = depth ?? int.MaxValue;
        if (root is not null)
        {
            var start = tree.FindLayout(root);
            if (start is null)
            {
                return null;
            }
            var own = Describe(start, maxDepth);
            if (IsListed(start))
            {
                return own;
            }
            // Keep an explicitly requested folded root so the caller receives the queried id.
            return
            [
                new UiNodeInfo(
                    Id: start.Id,
                    Role: start.Node.Role ?? UiRole.Group,
                    Rect: start.Rect,
                    States: [],
                    Layer: start.Layer,
                    Children: own.Count > 0 ? own : null),
            ];
        }

        var result = new List<UiNodeInfo>();
        for (var i = 0; i < roots.Count; i++)
        {
            result.AddRange(Describe(roots[i], maxDepth));
        }
        return result;
    }

    /// <summary>Builds the <c>ui.tree</c> / <c>editor.ui_tree</c> RPC payload as a <see cref="JsonObject"/> without reflection.</summary>
    public static JsonObject? DescribeUiTreeJson(
        UiSurface surface,
        string? root = null,
        int? depth = null,
        string? surfaceLabel = null)
    {
        var nodes = DescribeUiTree(surface, root, depth);
        if (nodes is null)
        {
            return null;
        }
        return new JsonObject
        {
            ["surface"] = surfaceLabel ?? surface.WindowId,
            ["scale"] = surface.Tree.Scale,
            ["nodes"] = ToJsonArray(nodes),
        };
    }

    public static JsonArray ToJsonArray(IReadOnlyList<UiNodeInfo> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        var arr = new JsonArray();
        for (var i = 0; i < nodes.Count; i++)
        {
            arr.Add((JsonNode)ToJsonObject(nodes[i]));
        }
        return arr;
    }

    public static JsonObject ToJsonObject(UiNodeInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var obj = new JsonObject
        {
            ["id"] = info.Id,
            ["role"] = FormatRole(info.Role),
        };
        if (info.Name is not null)
        {
            obj["name"] = info.Name;
        }
        obj["rect"] = new JsonObject
        {
            ["x"] = info.Rect.X,
            ["y"] = info.Rect.Y,
            ["width"] = info.Rect.Width,
            ["height"] = info.Rect.Height,
        };
        var states = new JsonArray();
        for (var i = 0; i < info.States.Count; i++)
        {
            states.Add((JsonNode?)JsonValue.Create(FormatState(info.States[i])));
        }
        obj["states"] = states;
        if (info.Tooltip is { } tip)
        {
            obj["tooltip"] = TooltipToJson(tip);
        }
        obj["layer"] = FormatLayer(info.Layer);
        if (info.Children is { Count: > 0 } children)
        {
            obj["children"] = ToJsonArray(children);
        }
        return obj;
    }

    private static JsonObject TooltipToJson(UiTooltip tip)
    {
        var obj = new JsonObject { ["title"] = tip.Title };
        if (tip.Description is not null) obj["description"] = tip.Description;
        if (tip.Data is not null) obj["data"] = JsonUtil.StringArray(tip.Data);
        if (tip.Shortcut is not null) obj["shortcut"] = tip.Shortcut;
        if (tip.Reason is not null) obj["reason"] = tip.Reason;
        if (tip.Doc is not null) obj["doc"] = tip.Doc;
        if (tip.Placement is { } placement) obj["placement"] = FormatPlacement(placement);
        return obj;
    }

    private static bool IsListed(LaidOutUiNode entry)
    {
        var n = entry.Node;
        return n.Role.HasValue
            || n.Name is not null
            || n.Text is not null
            || n.TextInput is not null
            || n.Image is not null
            || n.Icon is not null
            || n.Tooltip is not null
            || n.Panel is not null
            || UiNodeHelpers.IsInteractive(n)
            || UiNodeHelpers.IsFocusable(n);
    }

    private static string? NameOf(LaidOutUiNode entry)
    {
        var n = entry.Node;
        if (n.Name is not null) return n.Name;
        if (n.Text is not null) return n.Text.PlainText;
        return n.TextInput?.Placeholder ?? n.Tooltip?.Title ?? n.Panel;
    }

    internal static string FormatRole(UiRole role) => role switch
    {
        UiRole.Button => "button",
        UiRole.Checkbox => "checkbox",
        UiRole.Radio => "radio",
        UiRole.Switch => "switch",
        UiRole.Slider => "slider",
        UiRole.Textbox => "textbox",
        UiRole.List => "list",
        UiRole.ListItem => "listitem",
        UiRole.Tree => "tree",
        UiRole.TreeItem => "treeitem",
        UiRole.Grid => "grid",
        UiRole.GridCell => "gridcell",
        UiRole.Menu => "menu",
        UiRole.MenuItem => "menuitem",
        UiRole.TabList => "tablist",
        UiRole.Tab => "tab",
        UiRole.Toolbar => "toolbar",
        UiRole.RadioGroup => "radiogroup",
        UiRole.Dialog => "dialog",
        UiRole.Tooltip => "tooltip",
        UiRole.Separator => "separator",
        UiRole.Image => "image",
        UiRole.Group => "group",
        _ => "group",
    };

    private static string FormatLayer(UiLayer layer) => layer switch
    {
        UiLayer.Base => "base",
        UiLayer.Overlay => "overlay",
        UiLayer.Toast => "toast",
        UiLayer.Tooltip => "tooltip",
        UiLayer.Drag => "drag",
        _ => "base",
    };

    private static string FormatState(UiNodeState state) => state switch
    {
        UiNodeState.Hovered => "hovered",
        UiNodeState.Pressed => "pressed",
        UiNodeState.Focused => "focused",
        UiNodeState.FocusVisible => "focusVisible",
        UiNodeState.Selected => "selected",
        UiNodeState.Checked => "checked",
        UiNodeState.Expanded => "expanded",
        UiNodeState.Disabled => "disabled",
        _ => string.Empty,
    };

    private static string FormatPlacement(UiPlacement placement) => placement switch
    {
        UiPlacement.BottomStart => "bottom-start",
        UiPlacement.Bottom => "bottom",
        UiPlacement.BottomEnd => "bottom-end",
        UiPlacement.TopStart => "top-start",
        UiPlacement.Top => "top",
        UiPlacement.TopEnd => "top-end",
        UiPlacement.RightStart => "right-start",
        UiPlacement.Right => "right",
        UiPlacement.LeftStart => "left-start",
        UiPlacement.Left => "left",
        _ => "bottom",
    };
}
