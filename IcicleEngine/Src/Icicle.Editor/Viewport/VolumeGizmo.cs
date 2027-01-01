using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Icicle.Editor.Viewport;

/// <summary>Wireframe volume descriptor returned by <c>volume.list</c>.</summary>
public sealed record VolumeGizmoInfo(
    ulong Entity,
    string Shape,
    Vec3D HalfExtents,
    double Radius,
    double HalfHeight,
    double BlendRadius,
    bool Enabled,
    bool Unbound,
    double[] Matrix,
    ImmutableArray<string> Kinds);

/// <summary>One of the 6 cardinal face/extent resize handles (<c>+X/-X/+Y/-Y/+Z/-Z</c>) on a selected Volume.</summary>
public readonly record struct VolumeFaceHandle(int Axis, int Sign, Vec3D Position, Vec3D Normal);

/// <summary>Generates color-coded <c>render.debug_draw</c> wireframe shapes and 6-direction handles for bounded Volumes.</summary>
public static class VolumeGizmo
{
    private const double TwoPi = Math.PI * 2.0;
    private const double HandleDiamondSize = 0.08;

    private static readonly (string Kind, double[] Rgba)[] KindColors =
    [
        ("icicle.TriggerVolume", [0.15, 0.88, 0.45, 0.9]),
        ("icicle.KillVolume", [0.95, 0.22, 0.22, 0.9]),
        ("icicle.PostProcess", [0.72, 0.42, 0.96, 0.9]),
        ("icicle.SkyEnvironment", [0.58, 0.56, 0.98, 0.9]),
        ("icicle.PhysicsVolume", [0.22, 0.68, 0.98, 0.9]),
        ("icicle.BlockingVolume", [0.95, 0.62, 0.18, 0.9]),
        ("icicle.NavBoundsVolume", [0.15, 0.85, 0.85, 0.9]),
        ("icicle.NavModifierVolume", [0.98, 0.45, 0.20, 0.9]),
        ("icicle.AudioVolume", [0.95, 0.82, 0.22, 0.9]),
        ("icicle.LightmapImportanceVolume", [1.0, 0.92, 0.55, 0.95]),
        ("icicle.Water", [0.10, 0.60, 0.72, 0.9]),
        ("icicle.FogVolume", [0.70, 0.84, 0.90, 0.9]),
        ("icicle.Decal", [0.98, 0.62, 0.30, 0.9]),
    ];

    private static readonly double[] DefaultColor = [0.8, 0.86, 0.94, 0.8];

    internal readonly record struct Basis(Vec3D Origin, Vec3D Ux, Vec3D Uy, Vec3D Uz, double Sx, double Sy, double Sz)
    {
        public Vec3D Point(double lx, double ly, double lz) =>
            Origin + Ux * lx + Uy * ly + Uz * lz;
        public Vec3D Axis(int i) => i switch { 0 => Ux, 1 => Uy, _ => Uz };
    }

    /// <summary>A row for each Volume, whether it is selected or not.</summary>
    internal static async Task<JsonArray> ReadAsync(AppSession app, ulong[] selected) => (await app.CallAsync("volume.list"))?["volumes"] as JsonArray ?? [];

    /// <summary>The <c>render.debug_draw</c> shapes of what <see cref="ReadAsync"/> read; the selected ones have handles.</summary>
    internal static JsonArray ShapesJson(JsonArray rows, ulong[] selected) => ShapesJson(ParseList(rows), new HashSet<ulong>(selected));

    private static ImmutableArray<VolumeGizmoInfo> ParseList(JsonArray arr)
    {
        var builder = ImmutableArray.CreateBuilder<VolumeGizmoInfo>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            var entity = WorldCache.ReadEntity(obj["entity"]);
            var shape = JsonNodeHelpers.TryGetString(obj["shape"], out var s) ? s : "box";
            var he = ReadVec3(obj["halfExtents"], new Vec3D(1, 1, 1));
            var radius = JsonNodeHelpers.TryGetDouble(obj["radius"], out var r) ? r : 1.0;
            var halfHeight = JsonNodeHelpers.TryGetDouble(obj["halfHeight"], out var hh) ? hh : 1.0;
            var blendRadius = JsonNodeHelpers.TryGetDouble(obj["blendRadius"], out var br) ? br : 0.0;
            var enabled = !JsonNodeHelpers.TryGetBool(obj["enabled"], out var en) || en;
            var unbound = JsonNodeHelpers.TryGetBool(obj["unbound"], out var ub) && ub;
            var matrix = ReadMatrix(obj["matrix"]);
            var kinds = ImmutableArray.CreateBuilder<string>();
            if (obj["kinds"] is JsonArray ka)
            {
                foreach (var k in ka)
                {
                    if (JsonNodeHelpers.TryGetString(k, out var ks)) kinds.Add(ks);
                }
            }
            builder.Add(new VolumeGizmoInfo(entity, shape, he, radius, halfHeight, blendRadius, enabled, unbound, matrix, kinds.ToImmutable()));
        }
        return builder.MoveToImmutable();
    }

    /// <summary>Computes the 6 cardinal world-space face/extent handles (<c>±X, ±Y, ±Z</c>) for a bounded volume.</summary>
    public static IReadOnlyList<VolumeFaceHandle> Handles(VolumeGizmoInfo vol)
    {
        ArgumentNullException.ThrowIfNull(vol);
        if (vol.Unbound || BasisOf(vol.Matrix) is not { } b) return [];

        double ex, ey, ez;
        if (vol.Shape == "box")
        {
            ex = Math.Max(0.0, vol.HalfExtents.X) * b.Sx;
            ey = Math.Max(0.0, vol.HalfExtents.Y) * b.Sy;
            ez = Math.Max(0.0, vol.HalfExtents.Z) * b.Sz;
        }
        else if (vol.Shape == "sphere")
        {
            var r = Math.Max(0.0, vol.Radius);
            ex = r * b.Sx;
            ey = r * b.Sy;
            ez = r * b.Sz;
        }
        else
        {
            var r = Math.Max(0.0, vol.Radius) * Math.Max(b.Sx, b.Sz);
            var hh = Math.Max(0.0, vol.HalfHeight) * b.Sy;
            ex = r;
            ey = hh + r;
            ez = r;
        }

        return
        [
            new(0, 1, b.Point(ex, 0, 0), b.Ux),
            new(0, -1, b.Point(-ex, 0, 0), -b.Ux),
            new(1, 1, b.Point(0, ey, 0), b.Uy),
            new(1, -1, b.Point(0, -ey, 0), -b.Uy),
            new(2, 1, b.Point(0, 0, ez), b.Uz),
            new(2, -1, b.Point(0, 0, -ez), -b.Uz),
        ];
    }

    /// <summary>Builds JSON <c>render.debug_draw</c> shapes for all bounded volumes (plus translucent blend shell and 6-direction handles when selected).</summary>
    public static JsonArray ShapesJson(
        IReadOnlyList<VolumeGizmoInfo> volumes,
        IReadOnlySet<ulong> selectedEntities,
        bool includeHandles = true)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(selectedEntities);
        var outArr = new JsonArray();
        foreach (var vol in volumes)
        {
            if (vol.Unbound || BasisOf(vol.Matrix) is not { } b) continue;
            var selected = selectedEntities.Contains(vol.Entity);
            var width = selected ? 2.0 : 1.0;
            var mainColor = ColorFor(vol, selected, 1.0);
            EmitWireShape(outArr, b, vol, 0.0, mainColor, width);
            if (selected && vol.BlendRadius > 1e-4)
                EmitWireShape(outArr, b, vol, vol.BlendRadius, ColorFor(vol, true, 0.45), 1.0);
            if (selected && includeHandles)
                EmitHandles(outArr, b, vol, mainColor);
        }
        return outArr;
    }

    /// <summary>The box of each Decal, and an arrow along which it throws its Material. <paramref name="matrices"/> holds 12 numbers for each.</summary>
    public static JsonArray DecalShapesJson(ReadOnlySpan<double> matrices)
    {
        var outArr = new JsonArray();
        for (var i = 0; i + 12 <= matrices.Length; i += 12)
        {
            var box = new VolumeGizmoInfo(0, "box", new Vec3D(0.5, 0.5, 0.5), 0, 0, 0, true, false, matrices.Slice(i, 12).ToArray(), ["icicle.Decal"]);
            if (BasisOf(box.Matrix) is not { } b) continue;
            var color = ColorFor(box, true, 1.0);
            EmitWireShape(outArr, b, box, 0.0, color, 2.0);
            Vec3D At(double x, double z) => b.Point(x * b.Sx, 0, z * b.Sz);
            outArr.Add((JsonNode)Polyline([At(0, 0.5), At(0, 0)], false, 2.0, color, true));
            outArr.Add((JsonNode)Polyline([At(-0.05, 0.1), At(0, 0), At(0.05, 0.1)], false, 2.0, color, true));
        }
        return outArr;
    }

    private static void EmitHandles(JsonArray outArr, Basis b, VolumeGizmoInfo vol, double[] color)
    {
        foreach (var h in Handles(vol))
        {
            var u = b.Axis((h.Axis + 1) % 3) * HandleDiamondSize;
            var v = b.Axis((h.Axis + 2) % 3) * HandleDiamondSize;
            outArr.Add((JsonNode)Polyline(
                [h.Position + u, h.Position + v, h.Position - u, h.Position - v],
                closed: true,
                width: 2.0,
                color: color,
                depthTest: false));
        }
    }

    internal static void EmitWireShape(JsonArray outArr, Basis b, VolumeGizmoInfo vol, double expand, double[] color, double width)
    {
        if (vol.Shape == "box")
        {
            var hx = Math.Max(0.0, vol.HalfExtents.X) * b.Sx + expand;
            var hy = Math.Max(0.0, vol.HalfExtents.Y) * b.Sy + expand;
            var hz = Math.Max(0.0, vol.HalfExtents.Z) * b.Sz + expand;
            var b00 = b.Point(-hx, -hy, -hz);
            var b10 = b.Point(hx, -hy, -hz);
            var b11 = b.Point(hx, -hy, hz);
            var b01 = b.Point(-hx, -hy, hz);
            var t00 = b.Point(-hx, hy, -hz);
            var t10 = b.Point(hx, hy, -hz);
            var t11 = b.Point(hx, hy, hz);
            var t01 = b.Point(-hx, hy, hz);
            outArr.Add((JsonNode)Polyline([b00, b10, b11, b01], true, width, color, true));
            outArr.Add((JsonNode)Polyline([t00, t10, t11, t01], true, width, color, true));
            outArr.Add((JsonNode)Polyline([b00, t00], false, width, color, true));
            outArr.Add((JsonNode)Polyline([b10, t10], false, width, color, true));
            outArr.Add((JsonNode)Polyline([b11, t11], false, width, color, true));
            outArr.Add((JsonNode)Polyline([b01, t01], false, width, color, true));
            return;
        }

        if (vol.Shape == "sphere")
        {
            var r = Math.Max(0.0, vol.Radius);
            var ax = b.Ux * (r * b.Sx + expand);
            var ay = b.Uy * (r * b.Sy + expand);
            var az = b.Uz * (r * b.Sz + expand);
            outArr.Add((JsonNode)Arc(b.Origin, ax, ay, 0.0, TwoPi, width, color));
            outArr.Add((JsonNode)Arc(b.Origin, ax, az, 0.0, TwoPi, width, color));
            outArr.Add((JsonNode)Arc(b.Origin, az, ay, 0.0, TwoPi, width, color));
            return;
        }

        // Y-axis capsule.
        var cr = Math.Max(0.0, vol.Radius) * Math.Max(b.Sx, b.Sz) + expand;
        var hh = Math.Max(0.0, vol.HalfHeight) * b.Sy;
        var topC = b.Point(0, hh, 0);
        var botC = b.Point(0, -hh, 0);
        var cx = b.Ux * cr;
        var cy = b.Uy * cr;
        var cz = b.Uz * cr;
        outArr.Add((JsonNode)Arc(topC, cx, cz, 0.0, TwoPi, width, color));
        outArr.Add((JsonNode)Arc(botC, cx, cz, 0.0, TwoPi, width, color));
        outArr.Add((JsonNode)Arc(topC, cx, cy, 0.0, Math.PI, width, color));
        outArr.Add((JsonNode)Arc(botC, cx, -cy, 0.0, Math.PI, width, color));
        outArr.Add((JsonNode)Polyline([b.Point(cr, -hh, 0), b.Point(cr, hh, 0)], false, width, color, true));
        outArr.Add((JsonNode)Polyline([b.Point(-cr, -hh, 0), b.Point(-cr, hh, 0)], false, width, color, true));
        outArr.Add((JsonNode)Polyline([b.Point(0, -hh, cr), b.Point(0, hh, cr)], false, width, color, true));
        outArr.Add((JsonNode)Polyline([b.Point(0, -hh, -cr), b.Point(0, hh, -cr)], false, width, color, true));
    }

    private static double[] ColorFor(VolumeGizmoInfo vol, bool selected, double alphaScale)
    {
        var baseCol = DefaultColor;
        foreach (var (kind, col) in KindColors)
        {
            if (vol.Kinds.Contains(kind, StringComparer.Ordinal))
            {
                baseCol = col;
                break;
            }
        }
        var enabledFactor = vol.Enabled ? 1.0 : 0.35;
        var lift = selected ? 0.12 : 0.0;
        return
        [
            Math.Min(1.0, baseCol[0] + lift),
            Math.Min(1.0, baseCol[1] + lift),
            Math.Min(1.0, baseCol[2] + lift),
            Math.Min(1.0, baseCol[3] * enabledFactor * alphaScale),
        ];
    }

    internal static Basis? BasisOf(double[] m)
    {
        double m0 = m.Length > 0 ? m[0] : 1.0;
        double m1 = m.Length > 1 ? m[1] : 0.0;
        double m2 = m.Length > 2 ? m[2] : 0.0;
        double tx = m.Length > 3 ? m[3] : 0.0;
        double m4 = m.Length > 4 ? m[4] : 0.0;
        double m5 = m.Length > 5 ? m[5] : 1.0;
        double m6 = m.Length > 6 ? m[6] : 0.0;
        double ty = m.Length > 7 ? m[7] : 0.0;
        double m8 = m.Length > 8 ? m[8] : 0.0;
        double m9 = m.Length > 9 ? m[9] : 0.0;
        double m10 = m.Length > 10 ? m[10] : 1.0;
        double tz = m.Length > 11 ? m[11] : 0.0;
        var sx = Math.Sqrt(m0 * m0 + m4 * m4 + m8 * m8);
        var sy = Math.Sqrt(m1 * m1 + m5 * m5 + m9 * m9);
        var sz = Math.Sqrt(m2 * m2 + m6 * m6 + m10 * m10);
        if (sx <= 1e-6 || sy <= 1e-6 || sz <= 1e-6) return null;
        return new Basis(
            new Vec3D(tx, ty, tz),
            new Vec3D(m0 / sx, m4 / sx, m8 / sx),
            new Vec3D(m1 / sy, m5 / sy, m9 / sy),
            new Vec3D(m2 / sz, m6 / sz, m10 / sz),
            sx, sy, sz);
    }

    internal static JsonObject Polyline(Vec3D[] pts, bool closed, double width, double[] color, bool depthTest)
    {
        var arr = new JsonArray();
        foreach (var p in pts) arr.Add((JsonNode)p.ToJson());
        return new JsonObject
        {
            ["kind"] = "polyline",
            ["points"] = arr,
            ["closed"] = closed,
            ["width"] = width,
            ["color"] = new JsonArray(color[0], color[1], color[2], color[3]),
            ["depthTest"] = depthTest,
        };
    }

    internal static JsonObject Arc(Vec3D center, Vec3D x, Vec3D y, double start, double end, double width, double[] color) => new()
    {
        ["kind"] = "arc",
        ["center"] = center.ToJson(),
        ["x"] = x.ToJson(),
        ["y"] = y.ToJson(),
        ["start"] = start,
        ["end"] = end,
        ["width"] = width,
        ["color"] = new JsonArray(color[0], color[1], color[2], color[3]),
        ["depthTest"] = true,
    };

    private static Vec3D ReadVec3(JsonNode? node, Vec3D fallback)
    {
        if (node is JsonArray arr && arr.Count >= 3 &&
            JsonNodeHelpers.TryGetDouble(arr[0], out var x) &&
            JsonNodeHelpers.TryGetDouble(arr[1], out var y) &&
            JsonNodeHelpers.TryGetDouble(arr[2], out var z))
        {
            return new Vec3D(x, y, z);
        }
        return fallback;
    }

    internal static double[] ReadMatrix(JsonNode? node)
    {
        if (node is JsonArray arr && arr.Count >= 12)
        {
            var m = new double[12];
            for (var i = 0; i < 12; i++)
                m[i] = JsonNodeHelpers.TryGetDouble(arr[i], out var v) ? v : TransformGizmo.IdentityAffine[i];
            return m;
        }
        return (double[])TransformGizmo.IdentityAffine.Clone();
    }
}
