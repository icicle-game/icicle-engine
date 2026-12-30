using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Selection;

namespace Icicle.Editor.Viewport;

/// <summary>Draws how physics sees the selected Entities: their Collider or character, the parts of a Ragdoll, and how far a joint lets them move.</summary>
internal static class PhysicsGizmo
{
    private const string Collider = "icicle.Collider";
    private const string Collider2D = "icicle.Collider2D";
    private const string Hull = "icicle.ConvexHull";
    private const string Character = "icicle.CharacterController";
    private const string Character2D = "icicle.CharacterController2D";
    private const string Joint = "icicle.PhysicsJoint";
    private const string Ragdoll = "icicle.Ragdoll";
    private const string Part = "icicle.RagdollPart";
    private const string Place = "icicle.GlobalTransform";

    private static readonly string[] Drawn = [Collider, Collider2D, Character, Character2D, Joint, Ragdoll, Part];
    private static readonly string[] Read = [.. Drawn, Hull, Place];

    private static readonly double[] ColliderColor = [0.55, 0.95, 0.45, 0.9];
    private static readonly double[] CharacterColor = [0.35, 0.90, 0.95, 0.9];
    private static readonly double[] PartColor = [0.98, 0.72, 0.25, 0.9];
    private static readonly double[] LimitColor = [0.45, 0.72, 1.0, 0.9];
    private static readonly double[] TwistColor = [0.95, 0.50, 0.92, 0.9];

    /// <summary>Whether physics knows one of <paramref name="entities"/>.</summary>
    public static bool Shows(EntityIndex index, IEnumerable<ulong> entities) =>
        entities.Any(e => index.ComponentsOf(e).Any(static c => Drawn.Contains(c, StringComparer.Ordinal)));

    /// <summary>What <see cref="ShapesJson"/> needs: a row for each Entity it draws, and for those that their joints hang on.</summary>
    public static async Task<JsonArray> ReadAsync(AppSession app, EntityIndex index, IEnumerable<ulong> entities)
    {
        var rows = new Dictionary<ulong, JsonObject>();
        async Task<JsonObject> AddAsync(ulong entity, bool shown)
        {
            if (!rows.TryGetValue(entity, out var row))
            {
                var names = index.ComponentsOf(entity).Intersect(Read, StringComparer.Ordinal);
                var read = await app.CallAsync("world.get_components", new JsonObject { ["entity"] = entity, ["components"] = JsonUtil.StringArray(names) });
                rows[entity] = row = new JsonObject { ["entity"] = entity, ["shown"] = false, ["components"] = read!["components"]!.DeepClone() };
            }
            if (shown) row["shown"] = true;
            return row;
        }
        async Task AddPartAsync(ulong entity)
        {
            var row = await AddAsync(entity, shown: true);
            for (var above = index.ParentOf(entity); above is { } e && !index.ComponentsOf(entity).Contains(Ragdoll); (above, entity) = (index.ParentOf(e), e))
            {
                if (!index.ComponentsOf(e).Contains(Part)) continue;
                await AddAsync(e, shown: false);
                row["above"] = e;
                break;
            }
        }
        async Task AddPartsBelowAsync(ulong entity)
        {
            foreach (var child in index.ChildrenOf(entity))
            {
                if (index.ComponentsOf(child).Contains(Ragdoll)) continue;
                if (index.ComponentsOf(child).Contains(Part)) await AddPartAsync(child);
                await AddPartsBelowAsync(child);
            }
        }

        foreach (var entity in entities)
        {
            var components = index.ComponentsOf(entity);
            if (components.Contains(Part)) await AddPartAsync(entity);
            if (components.Contains(Ragdoll)) await AddPartsBelowAsync(entity);
            // A body or a character belongs to a root Entity, on any other these Components do nothing.
            var isRoot = index.ParentOf(entity) is null;
            if (components.Contains(Joint) || (isRoot && components.Intersect([Collider, Collider2D, Character, Character2D]).Any()))
            {
                var row = await AddAsync(entity, shown: true);
                foreach (var body in new[] { "bodyA", "bodyB" })
                {
                    if (ValueCodec.TryDecodeEntityId(row["components"]![Joint]?[body], out var held) && index.ComponentsOf(held.Raw).Length > 0) await AddAsync(held.Raw, shown: false);
                }
            }
        }
        return new JsonArray([.. rows.Values]);
    }

    /// <summary>The <c>render.debug_draw</c> shapes of what <see cref="ReadAsync"/> read. They show through everything, for most are inside a Mesh.</summary>
    public static JsonArray ShapesJson(JsonArray rows)
    {
        var byEntity = rows.ToDictionary(static row => row!["entity"]!.GetValue<ulong>(), static row => row!.AsObject());
        VolumeGizmo.Basis? At(JsonNode? entity) =>
            entity is not null && byEntity.TryGetValue(entity.GetValue<ulong>(), out var row) && row["components"]![Place]?["matrix"] is { } matrix ? VolumeGizmo.BasisOf(VolumeGizmo.ReadMatrix(matrix)) : null;

        var shapes = new JsonArray();
        foreach (var row in byEntity.Values)
        {
            if (!row["shown"]!.GetValue<bool>()) continue;
            var components = row["components"]!;
            if (components[Joint] is { } joint) EmitJoint(shapes, joint, At(joint["bodyA"]), At(joint["bodyB"]));
            if (At(row["entity"]) is not { } place) continue;
            if (components[Collider] is { } collider) EmitCollider(shapes, place, collider, components[Hull] as JsonArray);
            if (components[Collider2D] is { } flat) EmitCollider2D(shapes, place, flat);
            if (components[Character] is { } character) EmitCapsule(shapes, place, character, CharacterColor);
            if (components[Character2D] is { } flatCharacter) EmitCapsule(shapes, place, flatCharacter, CharacterColor);
            if (components[Part] is { } part) EmitPart(shapes, place, part, At(row["above"]));
        }
        foreach (var shape in shapes) shape!["depthTest"] = false;
        return shapes;
    }

    /// <summary>A Collider grows with its Entity, but a sphere stays one, and so does the round part of a capsule.</summary>
    private static void EmitCollider(JsonArray shapes, VolumeGizmo.Basis place, JsonNode collider, JsonArray? hull)
    {
        var still = place with { Sx = 1.0, Sy = 1.0, Sz = 1.0 };
        var across = Math.Max(place.Sx, place.Sz);
        var (radius, halfHeight) = (Number(collider["radius"]), Number(collider["halfHeight"]) * place.Sy);
        switch (collider["shape"]?.GetValue<string>())
        {
            case "box":
                Wire(shapes, place, "box", Vector(collider["halfExtents"]), 0, 0, ColliderColor);
                break;
            case "sphere":
                Wire(shapes, still, "sphere", default, radius * Math.Max(across, place.Sy), 0, ColliderColor);
                break;
            case "capsule":
                Wire(shapes, still, "capsule", default, radius * across, halfHeight, ColliderColor);
                break;
            case "cylinder":
                var (x, z) = (place.Ux * (radius * across), place.Uz * (radius * across));
                foreach (var y in new[] { -halfHeight, halfHeight })
                    shapes.Add((JsonNode)VolumeGizmo.Arc(place.Point(0, y, 0), x, z, 0.0, Math.Tau, 2.0, ColliderColor));
                foreach (var side in new[] { x, -x, z, -z })
                    Line(shapes, ColliderColor, place.Point(0, -halfHeight, 0) + side, place.Point(0, halfHeight, 0) + side);
                break;
            case "convexHull" when hull is not null:
                Vec3D[] corners = [.. hull.Select(Vector)];
                foreach (var (a, b) in EdgesOf(Array.ConvertAll(corners, Single)))
                    Line(shapes, ColliderColor, Scaled(place, corners[a]), Scaled(place, corners[b]));
                break;
        }
    }

    private static void EmitCollider2D(JsonArray shapes, VolumeGizmo.Basis place, JsonNode collider)
    {
        var (radius, halfHeight) = (Number(collider["radius"]), Number(collider["halfHeight"]) * place.Sy);
        switch (collider["shape"]?.GetValue<string>())
        {
            case "circle":
                radius *= Math.Max(place.Sx, place.Sy);
                shapes.Add((JsonNode)VolumeGizmo.Arc(place.Origin, place.Ux * radius, place.Uy * radius, 0.0, Math.Tau, 2.0, ColliderColor));
                break;
            case "capsule":
                radius *= place.Sx;
                shapes.Add((JsonNode)VolumeGizmo.Arc(place.Point(0, halfHeight, 0), place.Ux * radius, place.Uy * radius, 0.0, Math.PI, 2.0, ColliderColor));
                shapes.Add((JsonNode)VolumeGizmo.Arc(place.Point(0, -halfHeight, 0), place.Ux * radius, place.Uy * -radius, 0.0, Math.PI, 2.0, ColliderColor));
                Line(shapes, ColliderColor, place.Point(radius, -halfHeight, 0), place.Point(radius, halfHeight, 0));
                Line(shapes, ColliderColor, place.Point(-radius, -halfHeight, 0), place.Point(-radius, halfHeight, 0));
                break;
            default:
                var half = collider["halfExtents"] as JsonArray;
                var (w, h) = (Number(half?[0]), Number(half?[1]));
                (double X, double Y)[] corners = collider["shape"]?.GetValue<string>() == "polygon"
                    ? [.. (collider["vertices"] as JsonArray ?? []).Take((int)Number(collider["vertexCount"])).Select(static v => (Number(v![0]), Number(v[1])))]
                    : [(-w, -h), (w, -h), (w, h), (-w, h)];
                if (corners.Length > 1)
                    shapes.Add((JsonNode)VolumeGizmo.Polyline([.. corners.Select(c => place.Point(c.X * place.Sx, c.Y * place.Sy, 0))], true, 2.0, ColliderColor, false));
                break;
        }
    }

    /// <summary>A character does not grow with its Entity, and always stands upright.</summary>
    private static void EmitCapsule(JsonArray shapes, VolumeGizmo.Basis place, JsonNode character, double[] color) => Wire(
        shapes, new(place.Origin, Vec3D.UnitX, Vec3D.UnitY, Vec3D.UnitZ, 1.0, 1.0, 1.0), "capsule", default, Number(character["radius"]), Number(character["halfHeight"]), color);

    private static void EmitPart(JsonArray shapes, VolumeGizmo.Basis place, JsonNode part, VolumeGizmo.Basis? above)
    {
        var (from, to, radius) = (Vector(part["from"]), Vector(part["to"]), Number(part["radius"]));
        var length = (to - from).Length;
        var along = Vec3D.Normalize(length < 1e-4 ? to : to - from);
        if (along == Vec3D.Zero) along = Vec3D.UnitY;
        var across = Vec3D.Normalize(Vec3D.Cross(along, Math.Abs(along.X) < 0.7 ? Vec3D.UnitX : Vec3D.UnitZ));
        Wire(
            shapes, new(Scaled(place, (from + to) * 0.5), Turned(place, across), Turned(place, along), Turned(place, Vec3D.Cross(across, along)), 1.0, 1.0, 1.0),
            "capsule", default, radius * place.Sx, length * 0.5 * place.Sx, PartColor);

        var axis = Vec3D.Normalize(Vec3D.Cross(along, Vec3D.Cross(Vector(part["axis"]), along)));
        if (above is not { } parent || axis == Vec3D.Zero || part["rest"] is not JsonArray { Count: 4 } r) return;
        var rest = new Quaternion((float)Number(r[0]), (float)Number(r[1]), (float)Number(r[2]), (float)Number(r[3]));
        var (min, max, side, twist) = (Number(part["bendMin"]), Number(part["bendMax"]), Number(part["side"]), Number(part["twist"]));
        var size = 0.6 * (length + 2.0 * radius) * place.Sx;
        Vec3D World(Vec3D inRest)
        {
            var v = Vector3.Transform(Single(inRest), rest);
            return Turned(parent, new Vec3D(v.X, v.Y, v.Z));
        }
        Vec3D Toward(double bend, double swing) =>
            World((along * Math.Cos(bend) + Vec3D.Cross(axis, along) * Math.Sin(bend)) * Math.Cos(swing) + axis * Math.Sin(swing));
        Vec3D Rim(double bend, double swing) => place.Origin + Toward(bend, swing) * size;

        // Everywhere the part may point to: a slice for a hinge, and a cone around the middle of the bend for any other.
        var (middle, half) = ((min + max) * 0.5, (max - min) * 0.5);
        if (side <= 0.0)
        {
            Line(shapes, LimitColor, [place.Origin, .. Enumerable.Range(0, 25).Select(i => Rim(min + (max - min) * i / 24.0, 0.0)), place.Origin]);
        }
        else
        {
            Line(shapes, LimitColor, [.. Enumerable.Range(0, 49).Select(i => Rim(middle + half * Math.Cos(Math.Tau * i / 48.0), side * Math.Sin(Math.Tau * i / 48.0)))]);
            Line(shapes, LimitColor, Rim(min, 0.0), place.Origin, Rim(max, 0.0));
            Line(shapes, LimitColor, Rim(middle, -side), place.Origin, Rim(middle, side));
        }
        var (tip, forward) = (Rim(middle, 0.0), Toward(middle, 0.0));
        var (x, y) = (World(axis) * (0.25 * size), Vec3D.Cross(forward, World(axis)) * (0.25 * size));
        Vec3D Turn(double angle) => tip + x * Math.Cos(angle) + y * Math.Sin(angle);
        if (twist > 0.0) Line(shapes, TwistColor, [tip, .. Enumerable.Range(0, 17).Select(i => Turn(twist * (i / 8.0 - 1.0))), tip]);
    }

    /// <summary>Both anchors, and the way or the angle that the limits leave free.</summary>
    private static void EmitJoint(JsonArray shapes, JsonNode joint, VolumeGizmo.Basis? bodyA, VolumeGizmo.Basis? bodyB)
    {
        const uint FixedToWorld = 2;
        var world = new VolumeGizmo.Basis(Vec3D.Zero, Vec3D.UnitX, Vec3D.UnitY, Vec3D.UnitZ, 1.0, 1.0, 1.0);
        if (((uint)Number(joint["flags"]) & FixedToWorld) != 0) bodyA = world;
        if (bodyA is not { } a || bodyB is not { } b) return;
        var (from, to) = (Scaled(a, Vector(joint["anchorA"])), Scaled(b, Vector(joint["anchorB"])));
        var (min, max) = (Number(joint["minLimit"]), Number(joint["maxLimit"]));
        var axis = Vec3D.Normalize(Turned(a, Vector(joint["axisA"])));
        const double Size = 0.3;
        foreach (var anchor in new[] { from, to })
        {
            foreach (var arm in new[] { Vec3D.UnitX, Vec3D.UnitY, Vec3D.UnitZ })
                Line(shapes, PartColor, anchor - arm * 0.05, anchor + arm * 0.05);
        }
        Line(shapes, PartColor, from, to);
        switch (joint["kind"]?.GetValue<string>())
        {
            case "hinge":
                Line(shapes, PartColor, from - axis * Size, from + axis * Size);
                var own = Vector(joint["axisB"]);
                var x = Vec3D.Normalize(Vec3D.Cross(Vector(joint["axisA"]), Math.Abs(Vector(joint["axisA"]).X) < 0.7 ? Vec3D.UnitX : Vec3D.UnitZ));
                var (zero, quarter) = (Turned(a, x), Vec3D.Cross(axis, Turned(a, x)));
                Vec3D Rim(double angle) => from + (zero * Math.Cos(angle) + quarter * Math.Sin(angle)) * Size;
                if (min <= max) Line(shapes, LimitColor, [from, .. Enumerable.Range(0, 33).Select(i => Rim(min + (max - min) * i / 32.0)), from]);
                // Where the second body stands in it, which can only be told for axes that are the same in both.
                if ((own - Vector(joint["axisA"])).Length < 1e-3) Line(shapes, TwistColor, from, from + Turned(b, x) * Size);
                break;
            case "slider" when min <= max:
                Line(shapes, LimitColor, from + axis * min, from + axis * max);
                break;
            case "distance" when min <= max && (to - from).Length > 1e-4:
                var way = Vec3D.Normalize(to - from);
                Line(shapes, LimitColor, from + way * min, from + way * max);
                break;
        }
    }

    /// <summary>The edges of the hull, without those that only cut a flat face into triangles.</summary>
    private static IEnumerable<(int A, int B)> EdgesOf(Vector3[] points)
    {
        var faces = ConvexHullFaces.Triangulate(points);
        var normals = new Dictionary<(int, int), Vector3>();
        for (var i = 0; i < faces.Count; i += 3)
        {
            var (a, b, c) = (faces[i], faces[i + 1], faces[i + 2]);
            var normal = Vector3.Normalize(Vector3.Cross(points[b] - points[a], points[c] - points[a]));
            normals[(a, b)] = normals[(b, c)] = normals[(c, a)] = normal;
        }
        foreach (var ((a, b), normal) in normals)
        {
            if (a < b && normals.TryGetValue((b, a), out var other) && Vector3.Dot(normal, other) < 0.9999f) yield return (a, b);
        }
    }
    private static void Wire(JsonArray shapes, VolumeGizmo.Basis place, string shape, Vec3D halfExtents, double radius, double halfHeight, double[] color)
    {
        VolumeGizmo.EmitWireShape(shapes, place, new VolumeGizmoInfo(0, shape, halfExtents, radius, halfHeight, 0, true, false, [], []), 0.0, color, 2.0);
        if (shape != "capsule") return;
        // The other half of its round ends, which a thin limb seen from the side needs.
        foreach (var end in new[] { -1.0, 1.0 })
            shapes.Add((JsonNode)VolumeGizmo.Arc(place.Point(0, end * halfHeight, 0), place.Uz * radius, place.Uy * (end * radius), 0.0, Math.PI, 2.0, color));
    }

    private static void Line(JsonArray shapes, double[] color, params Vec3D[] points) =>
        shapes.Add((JsonNode)VolumeGizmo.Polyline(points, false, 2.0, color, false));

    private static Vec3D Turned(VolumeGizmo.Basis place, Vec3D direction) => place.Point(direction.X, direction.Y, direction.Z) - place.Origin;

    private static Vec3D Scaled(VolumeGizmo.Basis place, Vec3D point) => place.Point(point.X * place.Sx, point.Y * place.Sy, point.Z * place.Sz);

    private static double Number(JsonNode? node) => JsonNodeHelpers.TryGetDouble(node, out var number) ? number : 0.0;

    private static Vec3D Vector(JsonNode? node) => node is JsonArray { Count: >= 3 } v ? new(Number(v[0]), Number(v[1]), Number(v[2])) : Vec3D.Zero;

    private static Vector3 Single(Vec3D v) => new((float)v.X, (float)v.Y, (float)v.Z);
}
