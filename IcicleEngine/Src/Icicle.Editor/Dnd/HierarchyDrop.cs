using System.Text.Json.Nodes;

namespace Icicle.Editor.Dnd;

/// <summary>One visible row of the Hierarchy panel evaluated during drag-and-drop.</summary>
public sealed record DropRow(
    string Id,
    int Depth,
    bool Expanded,
    bool Instance,
    bool Derived);

/// <summary>Pointer position over the Hierarchy row list.</summary>
public readonly record struct DropPointer(int Row, double Fy, double X, double Indent);

public enum HierarchyDropKind
{
    Into,
    Line,
}

/// <summary>Computed Hierarchy drop placement (<c>into</c> parent row or insertion <c>line</c> at boundary/depth).</summary>
public sealed record HierarchyDrop(
    HierarchyDropKind Kind,
    string? Parent,
    string? Before = null,
    int Row = -1,
    int Depth = 0,
    int Boundary = 0)
{
    public JsonObject ToJson() => Kind == HierarchyDropKind.Into
        ? new JsonObject
        {
            ["kind"] = "into",
            ["parent"] = Parent,
            ["row"] = Row,
        }
        : new JsonObject
        {
            ["kind"] = "line",
            ["parent"] = Parent,
            ["before"] = Before,
            ["depth"] = Depth,
            ["boundary"] = Boundary,
        };

    public static HierarchyDrop? FromJson(JsonNode? node)
    {
        if (node is not JsonObject obj || !JsonNodeHelpers.TryGetString(obj["kind"], out var kind))
            return null;
        var parent = JsonNodeHelpers.TryGetString(obj["parent"], out var p) ? p : null;
        if (kind == "into")
        {
            var row = JsonNodeHelpers.TryGetInt64(obj["row"], out var r) ? (int)r : -1;
            return new HierarchyDrop(HierarchyDropKind.Into, parent, Row: row);
        }
        if (kind == "line")
        {
            var before = JsonNodeHelpers.TryGetString(obj["before"], out var b) ? b : null;
            var depth = JsonNodeHelpers.TryGetInt64(obj["depth"], out var d) ? (int)d : 0;
            var boundary = JsonNodeHelpers.TryGetInt64(obj["boundary"], out var bd) ? (int)bd : 0;
            return new HierarchyDrop(HierarchyDropKind.Line, parent, before, Depth: depth, Boundary: boundary);
        }
        return null;
    }

    /// <summary>
    /// Computes where <paramref name="dragged"/> lands at <paramref name="at"/>: top quarter inserts before,
    /// bottom quarter inserts after (first child when expanded, depth chosen by <c>X</c> when closing a subtree),
    /// middle drops <c>into</c>. Rejects cycles onto dragged entities/descendants and Scene Instance subtrees.
    /// </summary>
    public static HierarchyDrop? Compute(
        IReadOnlyList<DropRow> rows,
        IReadOnlyList<string> dragged,
        DropPointer at)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(dragged);
        var moving = new HashSet<string>(dragged, StringComparer.Ordinal);

        int? ParentOf(int i)
        {
            var depth = rows[i].Depth;
            for (var j = i - 1; j >= 0; j--)
            {
                if (rows[j].Depth < depth) return j;
            }
            return null;
        }

        int AncestorAt(int i, int depth)
        {
            var cur = i;
            while (rows[cur].Depth > depth)
                cur = ParentOf(cur)!.Value;
            return cur;
        }

        bool InDragged(int i)
        {
            for (int? cur = i; cur.HasValue; cur = ParentOf(cur.Value))
            {
                if (moving.Contains(rows[cur.Value].Id)) return true;
            }
            return false;
        }

        HierarchyDrop? Line(int? parent, int depth, int boundary)
        {
            var up = parent.HasValue ? rows[parent.Value] : null;
            if (up is not null && (up.Instance || up.Derived)) return null;
            string? before = null;
            for (var j = boundary; j < rows.Count; j++)
            {
                var r = rows[j];
                if (r.Depth < depth) break;
                if (r.Depth == depth && !moving.Contains(r.Id))
                {
                    before = r.Id;
                    break;
                }
            }
            return new HierarchyDrop(HierarchyDropKind.Line, up?.Id, before, Depth: depth, Boundary: boundary);
        }

        var idx = at.Row;
        if (idx < 0 || idx >= rows.Count) return Line(null, 0, rows.Count);
        var target = rows[idx];
        if (InDragged(idx)) return null;
        if (at.Fy < 0.25) return Line(ParentOf(idx), target.Depth, idx);
        if (at.Fy < 0.75)
        {
            if (target.Instance || target.Derived) return null;
            return new HierarchyDrop(HierarchyDropKind.Into, target.Id, Row: idx);
        }
        var next = idx + 1 < rows.Count ? rows[idx + 1] : null;
        if (target.Expanded && next is not null && next.Depth > target.Depth)
            return Line(idx, next.Depth, idx + 1);
        var shallowest = next?.Depth ?? 0;
        var indent = at.Indent > 0.0 ? at.Indent : 12.0;
        var desired = (int)Math.Round(at.X / indent, MidpointRounding.AwayFromZero);
        var depth = Math.Min(target.Depth, Math.Max(shallowest, desired));
        return Line(ParentOf(AncestorAt(idx, depth)), depth, idx + 1);
    }
}
