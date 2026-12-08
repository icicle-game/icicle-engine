using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Editor.Vfx;

public enum VfxNodeKind
{
    Spawn,
    Shape,
    Forces,
    Collision,
    Output,
}

public enum VfxPinType
{
    Particles,
    Event,
}

public enum VfxPinDirection
{
    In,
    Out,
}

public enum VfxConnectProblem
{
    Direction,
    Type,
    Fixed,
    Self,
    Cycle,
    TooManySubEmitters,
}

public static class VfxNodeKindExtensions
{
    public static string ToKey(this VfxNodeKind kind) => kind switch
    {
        VfxNodeKind.Spawn => "spawn",
        VfxNodeKind.Shape => "shape",
        VfxNodeKind.Forces => "forces",
        VfxNodeKind.Collision => "collision",
        VfxNodeKind.Output => "output",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static VfxNodeKind ParseKey(string key) => key switch
    {
        "spawn" => VfxNodeKind.Spawn,
        "shape" => VfxNodeKind.Shape,
        "forces" => VfxNodeKind.Forces,
        "collision" => VfxNodeKind.Collision,
        "output" => VfxNodeKind.Output,
        _ => throw new ArgumentException($"Unknown VFX node kind \"{key}\".", nameof(key)),
    };
}

public readonly record struct VfxVec2(double X, double Y);

public readonly record struct VfxView(double X, double Y, double Zoom);

public readonly record struct VfxPinRef(string Node, string Pin);

public sealed record VfxPinInfo(
    string Node,
    string Pin,
    VfxPinDirection Direction,
    VfxPinType Type,
    int Row);

public sealed record VfxGraphNode(
    string Id,
    int Emitter,
    VfxNodeKind Kind,
    ImmutableArray<VfxPinInfo> Pins);

public sealed record VfxWire(
    string Id,
    VfxPinRef From,
    VfxPinRef To,
    VfxPinType Type);

public sealed record VfxGraph(
    ImmutableArray<VfxGraphNode> Nodes,
    ImmutableArray<VfxWire> Wires);

/// <summary>
/// Pure immutable VFX node-graph model and bidirectional <c>.vfx</c> TOML mapper.
/// </summary>
public static class VfxGraphModel
{
    public static readonly ImmutableArray<VfxNodeKind> Stages =
    [
        VfxNodeKind.Spawn,
        VfxNodeKind.Shape,
        VfxNodeKind.Forces,
        VfxNodeKind.Collision,
        VfxNodeKind.Output,
    ];

    public const double NodeWidth = 176.0;
    public const double HeaderHeight = 32.0;
    public const double RowHeight = 20.0;
    private const double SummaryHeight = 20.0;
    private const double PadHeight = 8.0;
    private const double ColumnStride = NodeWidth + 56.0;
    private const double LaneStride = HeaderHeight + 2.0 * RowHeight + SummaryHeight + PadHeight + 48.0;
    public const double MinZoom = 0.25;
    public const double MaxZoom = 2.0;

    private readonly record struct PinSpec(string Pin, VfxPinDirection Direction, VfxPinType Type, int Row);
    private readonly record struct SubEmitterRef(int Source, string Trigger);

    private static readonly PinSpec ParticlesIn = new("in", VfxPinDirection.In, VfxPinType.Particles, 0);
    private static readonly PinSpec ParticlesOut = new("out", VfxPinDirection.Out, VfxPinType.Particles, 0);

    private static readonly TomlEmitSchema EmitSchema = new(new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["id"] = JsonSchemaValidator.StringSchema(),
            ["format"] = JsonSchemaValidator.StringSchema(),
            ["emitters"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["spawn"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["bursts"] = new JsonObject
                                {
                                    ["type"] = "array",
                                    ["items"] = new JsonObject { ["type"] = "object" },
                                },
                            },
                        },
                    },
                },
            },
        },
    });

    /// <summary>Returns a canonical minimal <c>icicle.vfx@1</c> document with a single default emitter.</summary>
    public static JsonObject DefaultDocument() => new()
    {
        ["format"] = "icicle.vfx@1",
        ["emitters"] = new JsonArray((JsonNode)new JsonObject { ["name"] = "emitter_0" }),
    };

    /// <summary>Parses a <c>.vfx</c> TOML document into a mutable-copy-safe <see cref="JsonObject"/>.</summary>
    public static JsonObject ParseToml(string text) => TomlCodec.Parse(text);

    /// <summary>Serializes a <c>.vfx</c> <see cref="JsonObject"/> back to TOML with <c>[[emitters]]</c> tables.</summary>
    public static string ToToml(JsonObject doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return TomlCodec.Emit(doc, EmitSchema);
    }

    public static JsonNode? ValueAt(JsonNode? root, params ReadOnlySpan<string> path)
    {
        var cur = root;
        foreach (var segment in path)
        {
            if (cur is not JsonObject obj || !obj.TryGetPropertyValue(segment, out cur))
                return null;
        }
        return cur;
    }

    public static ImmutableArray<JsonObject> EmittersOf(JsonObject doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc["emitters"] is not JsonArray arr) return [];
        var builder = ImmutableArray.CreateBuilder<JsonObject>(arr.Count);
        foreach (var item in arr)
        {
            if (item is JsonObject obj) builder.Add(obj);
        }
        return builder.ToImmutable();
    }

    public static int EmitterOf(string nodeId)
    {
        ArgumentNullException.ThrowIfNull(nodeId);
        var colon = nodeId.IndexOf(':', StringComparison.Ordinal);
        var span = colon < 0 ? nodeId.AsSpan() : nodeId.AsSpan(0, colon);
        return int.Parse(span, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    public static VfxNodeKind KindOf(string nodeId)
    {
        ArgumentNullException.ThrowIfNull(nodeId);
        var colon = nodeId.IndexOf(':', StringComparison.Ordinal);
        return VfxNodeKindExtensions.ParseKey(colon < 0 ? string.Empty : nodeId[(colon + 1)..]);
    }

    public static bool IsDeletable(string nodeId) =>
        KindOf(nodeId) is VfxNodeKind.Spawn or VfxNodeKind.Collision;

    /// <summary>Builds the stage nodes and fixed particle + editable event wires for <paramref name="doc"/>.</summary>
    public static VfxGraph BuildGraph(JsonObject doc)
    {
        var emitters = EmittersOf(doc);
        var nodes = ImmutableArray.CreateBuilder<VfxGraphNode>();
        var wires = ImmutableArray.CreateBuilder<VfxWire>();

        for (var i = 0; i < emitters.Length; i++)
        {
            var hasCollision = Collides(emitters, i);
            var stageList = new List<VfxNodeKind>(5);
            foreach (var stage in Stages)
            {
                if (stage != VfxNodeKind.Collision || hasCollision)
                    stageList.Add(stage);
            }

            for (var k = 0; k < stageList.Count; k++)
            {
                var kind = stageList[k];
                var id = string.Create(CultureInfo.InvariantCulture, $"{i}:{kind.ToKey()}");
                var pinSpecs = PinsFor(kind);
                var pins = ImmutableArray.CreateBuilder<VfxPinInfo>(pinSpecs.Length);
                foreach (var spec in pinSpecs)
                    pins.Add(new VfxPinInfo(id, spec.Pin, spec.Direction, spec.Type, spec.Row));
                nodes.Add(new VfxGraphNode(id, i, kind, pins.MoveToImmutable()));

                if (k > 0)
                {
                    var prevId = string.Create(CultureInfo.InvariantCulture, $"{i}:{stageList[k - 1].ToKey()}");
                    var to = new VfxPinRef(id, "in");
                    wires.Add(new VfxWire($"{to.Node}.{to.Pin}", new VfxPinRef(prevId, "out"), to, VfxPinType.Particles));
                }
            }

            var sub = SubEmitterOf(emitters[i]);
            if (sub is { } s && s.Source != i && s.Source >= 0 && s.Source < emitters.Length)
            {
                var from = s.Trigger == "onCollision"
                    ? new VfxPinRef(string.Create(CultureInfo.InvariantCulture, $"{s.Source}:collision"), "collision")
                    : new VfxPinRef(string.Create(CultureInfo.InvariantCulture, $"{s.Source}:forces"), "death");
                var to = new VfxPinRef(string.Create(CultureInfo.InvariantCulture, $"{i}:spawn"), "trigger");
                wires.Add(new VfxWire($"{to.Node}.{to.Pin}", from, to, VfxPinType.Event));
            }
        }

        return new VfxGraph(nodes.ToImmutable(), wires.ToImmutable());
    }

    /// <summary>Sub-emitters one source emitter may trigger; VFX asset loading rejects more.</summary>
    public const int MaxSubEmittersPerSource = 4;

    /// <summary>Validates wiring <paramref name="a"/> and <paramref name="b"/> (in either order); returns null if valid.</summary>
    public static VfxConnectProblem? ConnectProblem(JsonObject doc, VfxPinInfo a, VfxPinInfo b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Direction == b.Direction) return VfxConnectProblem.Direction;
        var (output, input) = OrderPins(a, b);
        if (output.Type != input.Type) return VfxConnectProblem.Type;
        if (output.Type == VfxPinType.Particles) return VfxConnectProblem.Fixed;
        var source = EmitterOf(output.Node);
        var target = EmitterOf(input.Node);
        if (source == target) return VfxConnectProblem.Self;
        var emitters = EmittersOf(doc);
        if (Reaches(emitters, target, source)) return VfxConnectProblem.Cycle;
        var others = 0;
        for (var j = 0; j < emitters.Length; j++)
        {
            if (j != target && j != source && SubEmitterOf(emitters[j])?.Source == source)
                others++;
        }
        return others >= MaxSubEmittersPerSource ? VfxConnectProblem.TooManySubEmitters : null;
    }

    /// <summary>Returns a new document with emitter <paramref name="emitterIndex"/>'s value at <paramref name="path"/> set.</summary>
    public static JsonObject WithParam(JsonObject doc, int emitterIndex, IReadOnlyList<string> path, JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Count == 0) throw new ArgumentException("Path must not be empty.", nameof(path));
        return Edit(doc, emitters =>
        {
            if (emitterIndex >= 0 && emitterIndex < emitters.Count && emitters[emitterIndex] is JsonObject emitter)
                SetIn(emitter, path, value?.DeepClone());
        });
    }

    /// <summary>Returns a new document with event pins <paramref name="a"/> and <paramref name="b"/> wired.</summary>
    public static JsonObject Connect(JsonObject doc, VfxPinInfo a, VfxPinInfo b)
    {
        var (output, input) = OrderPins(a, b);
        var targetIdx = EmitterOf(input.Node);
        var sourceIdx = EmitterOf(output.Node);
        var emitters = EmittersOf(doc);
        var prev = targetIdx >= 0 && targetIdx < emitters.Length
            ? ValueAt(emitters[targetIdx], "spawn", "subEmitter") as JsonObject
            : null;
        var sub = prev is not null ? (JsonObject)prev.DeepClone() : new JsonObject();
        sub["source"] = (long)sourceIdx;
        sub["trigger"] = output.Pin == "collision" ? "onCollision" : "onDeath";
        return WithParam(doc, targetIdx, ["spawn", "subEmitter"], sub);
    }

    /// <summary>Returns a new document without the incoming sub-emitter wire on <paramref name="emitterIndex"/>.</summary>
    public static JsonObject Disconnect(JsonObject doc, int emitterIndex) =>
        Edit(doc, emitters =>
        {
            if (emitterIndex >= 0 && emitterIndex < emitters.Count && emitters[emitterIndex] is JsonObject emitter)
                DropSubEmitter(emitter);
        });

    /// <summary>Computes which emitter indices <see cref="WithoutNodes"/> will remove (always keeping at least one).</summary>
    public static HashSet<int> RemovedEmitters(JsonObject doc, IEnumerable<string> nodeIds)
    {
        var removed = new HashSet<int>();
        foreach (var id in nodeIds)
        {
            if (KindOf(id) == VfxNodeKind.Spawn)
                removed.Add(EmitterOf(id));
        }
        var total = EmittersOf(doc).Length;
        if (removed.Count >= total && removed.Count > 0)
            removed.Remove(removed.Min());
        return removed;
    }

    /// <summary>
    /// Removes collision nodes (setting <c>update.collision.mode = "none"</c> and dropping <c>onCollision</c> wires)
    /// and spawn nodes (removing their emitter except the last one and reindexing remaining <c>subEmitter.source</c>).
    /// </summary>
    public static JsonObject WithoutNodes(JsonObject doc, IEnumerable<string> nodeIds)
    {
        var ids = nodeIds as IReadOnlyList<string> ?? nodeIds.ToArray();
        var collisions = new HashSet<int>();
        foreach (var id in ids)
        {
            if (KindOf(id) == VfxNodeKind.Collision)
                collisions.Add(EmitterOf(id));
        }
        var removed = RemovedEmitters(doc, ids);

        return Edit(doc, emitters =>
        {
            foreach (var c in collisions)
            {
                if (c >= 0 && c < emitters.Count && emitters[c] is JsonObject emitter)
                    SetIn(emitter, ["update", "collision", "mode"], JsonValue.Create("none"));
                foreach (var node in emitters)
                {
                    if (node is JsonObject e && SubEmitterOf(e) is { Trigger: "onCollision" } sub && sub.Source == c)
                        DropSubEmitter(e);
                }
            }

            var kept = new List<JsonObject>(emitters.Count);
            for (var i = 0; i < emitters.Count; i++)
            {
                if (!removed.Contains(i) && emitters[i] is JsonObject e)
                    kept.Add((JsonObject)e.DeepClone());
            }

            foreach (var e in kept)
            {
                var sub = SubEmitterOf(e);
                if (sub is not { } s) continue;
                if (removed.Contains(s.Source))
                {
                    DropSubEmitter(e);
                }
                else
                {
                    var below = 0;
                    foreach (var r in removed)
                    {
                        if (r < s.Source) below++;
                    }
                    SetIn(e, ["spawn", "subEmitter", "source"], JsonValue.Create((long)(s.Source - below)));
                }
            }

            emitters.Clear();
            foreach (var e in kept) emitters.Add((JsonNode?)e);
        });
    }

    /// <summary>Appends a new uniquely named emitter (<c>emitter_N</c>) to a copy of <paramref name="doc"/>.</summary>
    public static JsonObject WithEmitter(JsonObject doc)
    {
        var existing = EmittersOf(doc);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in existing)
        {
            if (JsonNodeHelpers.TryGetString(e["name"], out var n)) names.Add(n);
        }
        var idx = existing.Length;
        while (names.Contains(string.Create(CultureInfo.InvariantCulture, $"emitter_{idx}"))) idx++;
        var name = string.Create(CultureInfo.InvariantCulture, $"emitter_{idx}");

        var copy = (JsonObject)doc.DeepClone();
        var nextArr = new JsonArray();
        foreach (var e in existing) nextArr.Add(e.DeepClone());
        nextArr.Add((JsonNode?)new JsonObject { ["name"] = name });
        copy["emitters"] = nextArr;
        return copy;
    }

    /// <summary>Enables plane collision on emitter <paramref name="emitterIndex"/>.</summary>
    public static JsonObject WithCollision(JsonObject doc, int emitterIndex) =>
        WithParam(doc, emitterIndex, ["update", "collision", "mode"], JsonValue.Create("plane"));

    // Graph canvas geometry helpers.
    public static VfxVec2 ToGraph(VfxView view, VfxVec2 screen) =>
        new((screen.X - view.X) / view.Zoom, (screen.Y - view.Y) / view.Zoom);

    public static VfxVec2 ToScreen(VfxView view, VfxVec2 graph) =>
        new(graph.X * view.Zoom + view.X, graph.Y * view.Zoom + view.Y);

    public static VfxView ZoomAt(VfxView view, VfxVec2 screenPoint, double factor)
    {
        var zoom = Math.Clamp(view.Zoom * factor, MinZoom, MaxZoom);
        var k = zoom / view.Zoom;
        return new VfxView(
            screenPoint.X - (screenPoint.X - view.X) * k,
            screenPoint.Y - (screenPoint.Y - view.Y) * k,
            zoom);
    }

    public static int PinRows(VfxGraphNode node)
    {
        var maxRow = 0;
        foreach (var pin in node.Pins)
        {
            if (pin.Row > maxRow) maxRow = pin.Row;
        }
        return maxRow + 1;
    }

    public static double NodeHeight(VfxGraphNode node) =>
        HeaderHeight + PinRows(node) * RowHeight + SummaryHeight + PadHeight;

    public static VfxVec2 AutoPosition(string nodeId) =>
        new(Stages.IndexOf(KindOf(nodeId)) * ColumnStride, EmitterOf(nodeId) * LaneStride);

    public static VfxVec2 PinPoint(VfxVec2 nodeOrigin, VfxPinInfo pin) =>
        new(
            nodeOrigin.X + (pin.Direction == VfxPinDirection.In ? 0.0 : NodeWidth),
            nodeOrigin.Y + HeaderHeight + (pin.Row + 0.5) * RowHeight);

    public static VfxPinInfo? PinAt(
        IReadOnlyList<VfxGraphNode> nodes,
        Func<string, VfxVec2> positionOf,
        VfxVec2 point,
        double radius)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            var node = nodes[i];
            var origin = positionOf(node.Id);
            foreach (var pin in node.Pins)
            {
                var p = PinPoint(origin, pin);
                if (double.Hypot(point.X - p.X, point.Y - p.Y) <= radius)
                    return pin;
            }
        }
        return null;
    }

    public static VfxGraphNode? NodeAt(
        IReadOnlyList<VfxGraphNode> nodes,
        Func<string, VfxVec2> positionOf,
        VfxVec2 point)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            var node = nodes[i];
            var origin = positionOf(node.Id);
            if (point.X >= origin.X && point.X < origin.X + NodeWidth &&
                point.Y >= origin.Y && point.Y < origin.Y + NodeHeight(node))
            {
                return node;
            }
        }
        return null;
    }

    public static ImmutableArray<string> NodesIn(
        IReadOnlyList<VfxGraphNode> nodes,
        Func<string, VfxVec2> positionOf,
        double x0,
        double y0,
        double x1,
        double y1)
    {
        var left = Math.Min(x0, x1);
        var right = Math.Max(x0, x1);
        var top = Math.Min(y0, y1);
        var bottom = Math.Max(y0, y1);
        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var node in nodes)
        {
            var origin = positionOf(node.Id);
            if (origin.X <= right && origin.X + NodeWidth >= left &&
                origin.Y <= bottom && origin.Y + NodeHeight(node) >= top)
            {
                builder.Add(node.Id);
            }
        }
        return builder.ToImmutable();
    }

    public static VfxView Framed(
        IReadOnlyList<VfxGraphNode> nodes,
        Func<string, VfxVec2> positionOf,
        double width,
        double height)
    {
        if (nodes.Count == 0) return new VfxView(0.0, 0.0, 1.0);
        var left = double.PositiveInfinity;
        var top = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        var bottom = double.NegativeInfinity;
        foreach (var n in nodes)
        {
            var o = positionOf(n.Id);
            left = Math.Min(left, o.X);
            top = Math.Min(top, o.Y);
            right = Math.Max(right, o.X + NodeWidth);
            bottom = Math.Max(bottom, o.Y + NodeHeight(n));
        }
        const double side = 32.0;
        const double above = 64.0;
        var spanX = right - left;
        var spanY = bottom - top;
        if (spanX > width - 2.0 * side || spanY > height - above - side)
            return new VfxView(side - left, above - top, 1.0);
        return new VfxView((width - spanX) / 2.0 - left, above + (height - above - side - spanY) / 2.0 - top, 1.0);
    }

    /// <summary>Two smoothly joined quadratic Bezier curves (<c>[start, ctrl1, mid, ctrl2, end]</c>).</summary>
    public static VfxVec2[] WireCurve(VfxVec2 from, VfxVec2 to)
    {
        var d = Math.Max(40.0, Math.Abs(to.X - from.X) / 2.0);
        return
        [
            from,
            new VfxVec2(from.X + d, from.Y),
            new VfxVec2((from.X + to.X) / 2.0, (from.Y + to.Y) / 2.0),
            new VfxVec2(to.X - d, to.Y),
            to,
        ];
    }

    public static string? WireAt(
        IEnumerable<(string Id, IReadOnlyList<VfxVec2> Points)> curves,
        VfxVec2 point,
        double tolerance)
    {
        string? found = null;
        var best = tolerance;
        foreach (var (id, points) in curves)
        {
            var dist = DistanceToCurve(points, point);
            if (dist <= best)
            {
                best = dist;
                found = id;
            }
        }
        return found;
    }

    private static readonly PinSpec[] SpawnPins = [new("trigger", VfxPinDirection.In, VfxPinType.Event, 0), ParticlesOut];
    private static readonly PinSpec[] ShapePins = [ParticlesIn, ParticlesOut];
    private static readonly PinSpec[] ForcesPins = [ParticlesIn, ParticlesOut, new("death", VfxPinDirection.Out, VfxPinType.Event, 1)];
    private static readonly PinSpec[] CollisionPins = [ParticlesIn, ParticlesOut, new("collision", VfxPinDirection.Out, VfxPinType.Event, 1)];
    private static readonly PinSpec[] OutputPins = [ParticlesIn];

    private static PinSpec[] PinsFor(VfxNodeKind kind) => kind switch
    {
        VfxNodeKind.Spawn => SpawnPins,
        VfxNodeKind.Shape => ShapePins,
        VfxNodeKind.Forces => ForcesPins,
        VfxNodeKind.Collision => CollisionPins,
        VfxNodeKind.Output => OutputPins,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static SubEmitterRef? SubEmitterOf(JsonObject emitter)
    {
        if (ValueAt(emitter, "spawn", "subEmitter") is not JsonObject sub) return null;
        if (!JsonNodeHelpers.TryGetInt64(sub["source"], out var source)) return null;
        var trigger = JsonNodeHelpers.TryGetString(sub["trigger"], out var t) ? t : "onDeath";
        return new SubEmitterRef((int)source, trigger);
    }

    private static bool Collides(ImmutableArray<JsonObject> emitters, int index)
    {
        var modeNode = ValueAt(emitters[index], "update", "collision", "mode");
        if (modeNode is not null && (!JsonNodeHelpers.TryGetString(modeNode, out var mode) || mode != "none"))
            return true;
        foreach (var e in emitters)
        {
            if (SubEmitterOf(e) is { Trigger: "onCollision" } sub && sub.Source == index)
                return true;
        }
        return false;
    }

    private static bool Reaches(ImmutableArray<JsonObject> emitters, int from, int to)
    {
        var seen = new HashSet<int>();
        var queue = new Queue<int>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var at = queue.Dequeue();
            if (at == to) return true;
            if (!seen.Add(at)) continue;
            for (var j = 0; j < emitters.Length; j++)
            {
                if (SubEmitterOf(emitters[j])?.Source == at)
                    queue.Enqueue(j);
            }
        }
        return false;
    }

    private static (VfxPinInfo Output, VfxPinInfo Input) OrderPins(VfxPinInfo a, VfxPinInfo b) =>
        a.Direction == VfxPinDirection.Out ? (a, b) : (b, a);

    private static JsonObject Edit(JsonObject doc, Action<JsonArray> mutate)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var copy = (JsonObject)doc.DeepClone();
        if (copy["emitters"] is JsonArray arr)
            mutate(arr);
        return copy;
    }

    private static void SetIn(JsonObject root, IReadOnlyList<string> path, JsonNode? value)
    {
        var cur = root;
        for (var i = 0; i < path.Count - 1; i++)
        {
            var key = path[i];
            if (cur[key] is not JsonObject next)
            {
                next = new JsonObject();
                cur[key] = next;
            }
            cur = next;
        }
        cur[path[^1]] = value;
    }

    private static void DropSubEmitter(JsonObject emitter)
    {
        if (emitter["spawn"] is JsonObject spawn)
            spawn.Remove("subEmitter");
    }

    private static double DistanceToSegment(VfxVec2 p, VfxVec2 a, VfxVec2 b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lenSq = dx * dx + dy * dy;
        var t = lenSq == 0.0 ? 0.0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        return double.Hypot(p.X - (a.X + t * dx), p.Y - (a.Y + t * dy));
    }

    private static double DistanceToCurve(IReadOnlyList<VfxVec2> points, VfxVec2 p)
    {
        var best = double.PositiveInfinity;
        for (var i = 0; i + 2 < points.Count; i += 2)
        {
            var p0 = points[i];
            var c = points[i + 1];
            var p1 = points[i + 2];
            var last = p0;
            for (var s = 1; s <= 16; s++)
            {
                var t = s / 16.0;
                var u = 1.0 - t;
                var next = new VfxVec2(
                    u * u * p0.X + 2.0 * u * t * c.X + t * t * p1.X,
                    u * u * p0.Y + 2.0 * u * t * c.Y + t * t * p1.Y);
                best = Math.Min(best, DistanceToSegment(p, last, next));
                last = next;
            }
        }
        return best;
    }
}
