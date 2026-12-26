using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Physics.Nav;

/// <summary>Steering status reported by <see cref="NavComponents.NavAgentState"/>.</summary>
public enum NavAgentStatus : uint
{
    Idle = 0,
    Moving = 1,
    Arrived = 2,
    Unreachable = 3,
}

internal readonly record struct CachedAgentPath(
    NavMesh Mesh,
    Vector3 Start,
    Vector3 Target,
    Vector3[] Path,
    int WaypointIndex);

/// <summary>Runtime NavMesh resource holder inserted by <see cref="NavPlugin"/>.</summary>
public sealed class NavMeshStore
{
    internal readonly NavQueryScratch Scratch = new();
    internal readonly List<Entity> AgentEntities = [];
    internal readonly Dictionary<Entity, CachedAgentPath> PathCache = [];
    internal int PathSearches;
    private NavMesh? _mesh;

    public NavMesh? Mesh
    {
        get => _mesh;
        set
        {
            if (!ReferenceEquals(_mesh, value))
            {
                _mesh = value;
                PathCache.Clear();
            }
        }
    }

    public void Set(NavMesh? mesh) => Mesh = mesh;

    public void Clear() => Mesh = null;
}

/// <summary>ECS Component definitions registered by <see cref="NavPlugin"/>.</summary>
public static class NavComponents
{
    public static ComponentDefinition NavAgentState { get; } = ComponentDefinition.Define(
        "icicle.NavAgentState",
        ComponentSchema.Create(
            ("status", FieldSchema.EnumOf("idle", "moving", "arrived", "unreachable")),
            ("remainingDistance", FieldSchema.F32),
            ("nextWaypoint", FieldSchema.Vec3f)),
        derived: true);

    public static ComponentDefinition NavAgent { get; } = ComponentDefinition.Define(
        "icicle.NavAgent",
        ComponentSchema.Create(
            ("target", FieldSchema.Vec3f),
            ("speed", FieldSchema.F32.Default(4f).Bounds(min: 0)),
            ("stoppingDistance", FieldSchema.F32.Default(0.25f).Bounds(min: 0.01)),
            ("active", FieldSchema.U32)),
        requires: [NavAgentState, CoreComponents.Transform]);
}

/// <summary>ECS Resource definitions registered by <see cref="NavPlugin"/>.</summary>
public static class NavResources
{
    public static ResourceDefinition NavMeshResource { get; } =
        ResourceDefinition.DefineObject<NavMeshStore>("icicle.NavMesh", state: false);
}

/// <summary>Collects world-space triangles from static non-sensor colliders and filters them by Nav volumes.</summary>
public static class NavGeometry
{
    // Corner i of a box is at +X, +Y, +Z where bit 0, 1, 2 of i is set. Counter-clockwise from outside: +Y, -Y, +X, -X, +Z, -Z.
    private static readonly int[] BoxTriangles =
        [2, 6, 7, 2, 7, 3, 0, 1, 5, 0, 5, 4, 1, 3, 7, 1, 7, 5, 0, 4, 6, 0, 6, 2, 4, 5, 7, 4, 7, 6, 0, 2, 3, 0, 3, 1];

    /// <summary>How far, in metres, a flat face may lie inside the round surface it stands for.</summary>
    private const float RoundTolerance = 0.01f;

    /// <summary>
    /// Collects world-space triangles from the static non-sensor 3D bodies of the Physics World in ascending Entity order.
    /// </summary>
    public static float[] CollectStaticColliderTriangles(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        var bodies = new List<(Entity Entity, RigidBodyDesc Body)>();
        world.Query(new QuerySpec(BodyRows.Terms)).ForEach((entity, row) =>
        {
            if (!BodyRows.IsRoot(row) || BodyRows.IsDisabled(row)) return;
            var body = BodyRows.Read(row);
            if (body.Kind == RigidBodyKind.Static && (body.Surface.Flags & ColliderFlags.Sensor) == 0) bodies.Add((entity, body));
        });
        bodies.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));

        var tris = new List<float>(bodies.Count * 12 * 9);
        foreach (var (_, body) in bodies)
        {
            foreach (var corner in Triangulate(body.Shape3D))
            {
                var p = Vector3.Transform(corner, body.Rotation) + body.Position;
                tris.AddRange([p.X, p.Y, p.Z]);
            }
        }
        return PhysicsVolumes.FilterNavTrianglesByVolumes(world, tris.ToArray());
    }

    /// <summary>The surface of a shape as triangles, counter-clockwise from outside.</summary>
    private static IEnumerable<Vector3> Triangulate(QueryShape shape)
    {
        switch (shape.Kind)
        {
            case ColliderShapeKind.Box:
                var box = BoxCorners(shape.HalfExtents);
                return BoxTriangles.Select(i => box[i]);
            case ColliderShapeKind.ConvexHull:
                var hull = shape.Vertices ?? [];
                return ConvexHullFaces.Triangulate(hull).Select(i => hull[i]);
            case ColliderShapeKind.Cylinder:
                return Turned(shape.Radius, [(0, -shape.HalfHeight), (shape.Radius, -shape.HalfHeight), (shape.Radius, shape.HalfHeight), (0, shape.HalfHeight)]);
            default:
                // A sphere is a capsule without a middle. Each half ends at the equator, so the middle joins two full rings.
                var middle = shape.Kind == ColliderShapeKind.Capsule ? shape.HalfHeight : 0f;
                var quarter = Segments(shape.Radius) / 4;
                (float, float) Ring(int i, float y)
                {
                    var (sin, cos) = MathF.SinCos(MathF.PI / 2 * i / quarter);
                    return (shape.Radius * cos, shape.Radius * sin + y);
                }
                return Turned(shape.Radius,
                [
                    .. Enumerable.Range(-quarter, quarter + 1).Select(i => Ring(i, -middle)),
                    .. Enumerable.Range(0, quarter + 1).Select(i => Ring(i, middle)),
                ]);
        }
    }

    /// <summary>How many flat sides stand for a circle of this radius: a multiple of four, at most 128.</summary>
    private static int Segments(float radius)
    {
        var sides = MathF.PI / MathF.Acos(1 - MathF.Min(RoundTolerance / MathF.Max(radius, RoundTolerance), 1));
        return Math.Clamp((int)MathF.Ceiling(sides / 4) * 4, 8, 128);
    }

    /// <summary>Turns an outline of (distance from the Y axis, height) points, from the bottom up, around the Y axis.</summary>
    private static IEnumerable<Vector3> Turned(float radius, (float Radius, float Y)[] outline)
    {
        var sides = Segments(radius);
        for (var side = 0; side < sides; side++)
        {
            Vector3 At((float Radius, float Y) point, int turn)
            {
                var (sin, cos) = MathF.SinCos(2 * MathF.PI * (turn % sides) / sides);
                return new Vector3(point.Radius * cos, point.Y, point.Radius * sin);
            }
            for (var i = 1; i < outline.Length; i++)
            {
                var (low, high) = (outline[i - 1], outline[i]);
                Vector3 a = At(low, side), b = At(low, side + 1), c = At(high, side), d = At(high, side + 1);
                if (low.Radius > 0) { yield return a; yield return c; yield return b; }
                if (high.Radius > 0) { yield return b; yield return c; yield return d; }
            }
        }
    }

    private static Vector3[] BoxCorners(Vector3 half) =>
        [.. Enumerable.Range(0, 8).Select(i => half * new Vector3((i & 1) * 2 - 1, (i & 2) - 1, (i >> 2) * 2 - 1))];
}

/// <summary>
/// Navigation Plugin (<c>icicle.nav</c>) integrating pure C# <see cref="NavMeshBaker"/> / <see cref="NavMesh"/>,
/// <c>NavAgent</c> steering, <c>NavBoundsVolume</c> / <c>NavModifierVolume</c>, and all <c>nav.*</c> RPC methods.
/// Works both standalone and alongside <see cref="PhysicsPlugin"/>.
/// </summary>
public static class NavPlugin
{
    public const string Name = "icicle.nav";
    public const string StepSystemId = "icicle.nav.step";
    public const string BackendName = "managed-csharp";

    private static readonly int AgentTargetOff = NavComponents.NavAgent.Schema.GetField("target").WordOffset;
    private static readonly int AgentSpeedOff = NavComponents.NavAgent.Schema.GetField("speed").WordOffset;
    private static readonly uint AgentSpeedMask = NavComponents.NavAgent.Schema.GetField("speed").Field.Mask![0];
    private static readonly int AgentStopOff = NavComponents.NavAgent.Schema.GetField("stoppingDistance").WordOffset;
    private static readonly uint AgentStopMask = NavComponents.NavAgent.Schema.GetField("stoppingDistance").Field.Mask![0];
    private static readonly int AgentActiveOff = NavComponents.NavAgent.Schema.GetField("active").WordOffset;

    private static readonly int StateStatusOff = NavComponents.NavAgentState.Schema.GetField("status").WordOffset;
    private static readonly int StateRemOff = NavComponents.NavAgentState.Schema.GetField("remainingDistance").WordOffset;
    private static readonly int StateWpOff = NavComponents.NavAgentState.Schema.GetField("nextWaypoint").WordOffset;

    private static readonly int TfTransOff = CoreComponents.Transform.Schema.GetField("translation").WordOffset;
    private static readonly int CmVelOff = PhysicsComponents.CharacterMove.Schema.GetField("velocity").WordOffset;

    private static readonly Comparer<Entity> ByRaw = Comparer<Entity>.Create(static (a, b) => a.Raw.CompareTo(b.Raw));

    private static float Hypot2(float x, float z) => MathF.Sqrt(x * x + z * z);

    private static void WriteAgentState(Span<uint> words, int baseW, NavAgentStatus status, float remaining, float wx, float wy, float wz)
    {
        words[baseW + StateStatusOff] = (uint)status;
        words[baseW + StateRemOff] = FieldSchema.FloatToCanonicalBits(remaining);
        words[baseW + StateWpOff] = FieldSchema.FloatToCanonicalBits(wx);
        words[baseW + StateWpOff + 1] = FieldSchema.FloatToCanonicalBits(wy);
        words[baseW + StateWpOff + 2] = FieldSchema.FloatToCanonicalBits(wz);
    }

    public static NavMesh BakeFromWorld(World world, NavBakeParams? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        var tris = NavGeometry.CollectStaticColliderTriangles(world);
        var baked = NavMeshBaker.Bake(tris, parameters ?? new NavBakeParams());
        world.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Set(baked);
        return baked;
    }

    public static SystemDefinition StepSystem { get; } = SystemDefinition.Define(
        StepSystemId,
        on: CoreSchedules.FixedUpdate,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["store"] = SystemParam.Res(NavResources.NavMeshResource),
            ["fixed"] = SystemParam.Res(CoreResources.FixedTime),
            ["agents"] = SystemParam.Query([
                QueryTerm.Read(NavComponents.NavAgent),
                QueryTerm.Write(NavComponents.NavAgentState),
                QueryTerm.Write(CoreComponents.Transform),
            ]),
            ["moves"] = SystemParam.Query([QueryTerm.Write(PhysicsComponents.CharacterMove)]),
        },
        run: static ctx =>
        {
            var agents = ctx.Query("agents");
            var store = ctx.Resource<NavMeshStore>("store");
            if (!agents.Any())
            {
                store.PathCache.Clear();
                return;
            }

            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("fixed")[0]);
            var moves = ctx.Query("moves");

            var entities = store.AgentEntities;
            entities.Clear();
            agents.ForEachChunk((chunk, from, to) =>
            {
                var ents = chunk.Entities;
                for (var r = from; r < to; r++) entities.Add(ents[r]);
            });
            if (entities.Count > 1) entities.Sort(ByRaw);

            var aLoc = new RowLocation();
            var mLoc = new RowLocation();
            var mesh = store.Mesh;

            for (var ei = 0; ei < entities.Count; ei++)
            {
                var entity = entities[ei];
                if (!agents.Locate(entity, ref aLoc) || aLoc.Chunk is null) continue;
                var aChunk = aLoc.Chunk;
                var aRow = aLoc.Row;
                if (!aChunk.TryGetColumn(NavComponents.NavAgent, out var agCol) ||
                    !aChunk.TryGetColumn(NavComponents.NavAgentState, out var stCol) ||
                    !aChunk.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    continue;

                var agBase = aRow * agCol.StrideWords;
                var stBase = aRow * stCol.StrideWords;
                var tfBase = aRow * tfCol.StrideWords;
                var agWords = agCol.Words;
                var agFloats = agCol.Floats;
                var stWords = stCol.Words;
                var tfWords = tfCol.Words;
                var tfFloats = tfCol.Floats;

                var pos = new Vector3(tfFloats[tfBase + TfTransOff], tfFloats[tfBase + TfTransOff + 1], tfFloats[tfBase + TfTransOff + 2]);
                var target = new Vector3(agFloats[agBase + AgentTargetOff], agFloats[agBase + AgentTargetOff + 1], agFloats[agBase + AgentTargetOff + 2]);
                var speed = BitConverter.UInt32BitsToSingle(agWords[agBase + AgentSpeedOff] ^ AgentSpeedMask);
                var stopDist = BitConverter.UInt32BitsToSingle(agWords[agBase + AgentStopOff] ^ AgentStopMask);
                var active = agWords[agBase + AgentActiveOff];

                var hasMove = moves.Locate(entity, ref mLoc) && mLoc.Chunk is not null;

                if (active == 0u)
                {
                    store.PathCache.Remove(entity);
                    WriteAgentState(stWords, stBase, NavAgentStatus.Idle, 0f, pos.X, pos.Y, pos.Z);
                    continue;
                }

                var distToGoal = Hypot2(target.X - pos.X, target.Z - pos.Z);
                if (distToGoal <= stopDist)
                {
                    store.PathCache.Remove(entity);
                    WriteAgentState(stWords, stBase, NavAgentStatus.Arrived, distToGoal, target.X, target.Y, target.Z);
                    if (hasMove && mLoc.Chunk!.TryGetColumn(PhysicsComponents.CharacterMove, out var mvCol))
                    {
                        var mb = mLoc.Row * mvCol.StrideWords + CmVelOff;
                        mvCol.Words[mb] = 0u;
                        mvCol.Words[mb + 2] = 0u;
                    }
                    continue;
                }

                if (mesh is null || mesh.Polys.Count == 0)
                {
                    store.PathCache.Remove(entity);
                    WriteAgentState(stWords, stBase, NavAgentStatus.Unreachable, 0f, pos.X, pos.Y, pos.Z);
                    continue;
                }

                Vector3[] path;
                int wpIdx;
                if (store.PathCache.TryGetValue(entity, out var cached) &&
                    ReferenceEquals(cached.Mesh, mesh) &&
                    cached.Target == target &&
                    Vector3.DistanceSquared(cached.Start, pos) <= speed * dt * speed * dt)
                {
                    path = cached.Path;
                    wpIdx = cached.WaypointIndex;
                }
                else
                {
                    path = mesh.FindPath(pos.X, pos.Y, pos.Z, target.X, target.Y, target.Z, 512, store.Scratch);
                    store.PathSearches++;
                    wpIdx = 1;
                }

                if (path.Length < 2)
                {
                    store.PathCache[entity] = new CachedAgentPath(mesh, pos, target, path, 0);
                    WriteAgentState(stWords, stBase, NavAgentStatus.Unreachable, 0f, pos.X, pos.Y, pos.Z);
                    continue;
                }

                var wp = path[wpIdx];
                while (wpIdx + 1 < path.Length)
                {
                    if (Hypot2(wp.X - pos.X, wp.Z - pos.Z) > 0.05f) break;
                    wpIdx++;
                    wp = path[wpIdx];
                }

                var remaining = Hypot2(wp.X - pos.X, wp.Z - pos.Z);
                for (var i = wpIdx; i + 1 < path.Length; i++)
                {
                    remaining += Hypot2(path[i + 1].X - path[i].X, path[i + 1].Z - path[i].Z);
                }

                var dx = wp.X - pos.X;
                var dz = wp.Z - pos.Z;
                var len = Hypot2(dx, dz);
                // Never overshoot the waypoint in one step, or a fast agent flips back and forth across a corner.
                var moveSpeed = MathF.Min(speed, len / dt);
                var vx = len > 1e-5f ? (dx / len) * moveSpeed : 0f;
                var vz = len > 1e-5f ? (dz / len) * moveSpeed : 0f;

                var nextStart = pos;
                if (hasMove && mLoc.Chunk!.TryGetColumn(PhysicsComponents.CharacterMove, out var moveCol))
                {
                    var mb = mLoc.Row * moveCol.StrideWords + CmVelOff;
                    moveCol.Words[mb] = FieldSchema.FloatToCanonicalBits(vx);
                    moveCol.Words[mb + 2] = FieldSchema.FloatToCanonicalBits(vz);
                    // The character moves after this system; expect it one step further along.
                    nextStart = new Vector3(pos.X + vx * dt, pos.Y, pos.Z + vz * dt);
                }
                else
                {
                    var stepDist = MathF.Min(len, speed * dt);
                    var nx = len > 1e-5f ? pos.X + (dx / len) * stepDist : pos.X;
                    var nz = len > 1e-5f ? pos.Z + (dz / len) * stepDist : pos.Z;
                    tfWords[tfBase + TfTransOff] = FieldSchema.FloatToCanonicalBits(nx);
                    tfWords[tfBase + TfTransOff + 1] = FieldSchema.FloatToCanonicalBits(wp.Y);
                    tfWords[tfBase + TfTransOff + 2] = FieldSchema.FloatToCanonicalBits(nz);
                    nextStart = new Vector3(nx, wp.Y, nz);
                }

                store.PathCache[entity] = new CachedAgentPath(mesh, nextStart, target, path, wpIdx);
                WriteAgentState(stWords, stBase, NavAgentStatus.Moving, remaining, wp.X, wp.Y, wp.Z);
            }

            foreach (var key in store.PathCache.Keys)
            {
                if (entities.BinarySearch(key, ByRaw) < 0) store.PathCache.Remove(key);
            }
        });

    private static readonly JsonObject NumberArraySchema = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.NumberSchema());

    public static InspectionMethodDefinition BakeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "nav.bake",
        "Bakes the World's static Colliders (filtered by Nav volumes) into the active NavMesh.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["cellSize"] = JsonSchemaValidator.NumberSchema(),
            ["agentRadius"] = JsonSchemaValidator.NumberSchema(),
            ["agentHeight"] = JsonSchemaValidator.NumberSchema(),
            ["maxClimb"] = JsonSchemaValidator.NumberSchema(),
            ["maxSlopeAngle"] = JsonSchemaValidator.NumberSchema(),
        }),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["polygons"] = JsonSchemaValidator.IntegerSchema(0),
                ["portals"] = JsonSchemaValidator.IntegerSchema(0),
                ["backend"] = JsonSchemaValidator.StringSchema(),
            },
            required: ["polygons", "portals", "backend"]),
        static (p, ctx) =>
        {
            var defaults = new NavBakeParams();
            var settings = new NavBakeParams(
                CellSize: PhysicsMethods.TryGetDouble(p["cellSize"], out var cs) ? (float)cs : defaults.CellSize,
                AgentRadius: PhysicsMethods.TryGetDouble(p["agentRadius"], out var ar) ? (float)ar : defaults.AgentRadius,
                AgentHeight: PhysicsMethods.TryGetDouble(p["agentHeight"], out var ah) ? (float)ah : defaults.AgentHeight,
                MaxClimb: PhysicsMethods.TryGetDouble(p["maxClimb"], out var mc) ? (float)mc : defaults.MaxClimb,
                MaxSlopeRad: PhysicsMethods.TryGetDouble(p["maxSlopeAngle"], out var ms) ? (float)ms : defaults.MaxSlopeRad);
            var mesh = BakeFromWorld(ctx.App.World, settings);
            return new JsonObject
            {
                ["polygons"] = mesh.Polys.Count,
                ["portals"] = mesh.PortalCount,
                ["backend"] = BackendName,
            };
        });

    public static InspectionMethodDefinition FindPathMethod { get; } = InspectionMethodDefinition.DefineSync(
        "nav.find_path",
        "Computes a smoothed 3D NavMesh path from start to goal.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["start"] = NumberArraySchema,
                ["goal"] = NumberArraySchema,
                ["maxPoints"] = JsonSchemaValidator.IntegerSchema(1),
            },
            required: ["start", "goal"]),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["points"] = JsonSchemaValidator.ArraySchema(NumberArraySchema) },
            required: ["points"]),
        static (p, ctx) =>
        {
            var arr = new JsonArray();
            var mesh = ctx.App.World.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Mesh;
            if (mesh is not null)
            {
                var s = PhysicsMethods.ReadVec3(p["start"], "start");
                var g = PhysicsMethods.ReadVec3(p["goal"], "goal");
                var maxPts = PhysicsMethods.TryGetInt64(p["maxPoints"], out var mp) ? (int)Math.Clamp(mp, 1, 65536) : 512;
                foreach (var pt in mesh.FindPath(s.X, s.Y, s.Z, g.X, g.Y, g.Z, maxPts))
                {
                    arr.Add((JsonNode?)PhysicsMethods.FloatArray(pt.X, pt.Y, pt.Z));
                }
            }
            return new JsonObject { ["points"] = arr };
        });

    public static InspectionMethodDefinition NearestPointMethod { get; } = InspectionMethodDefinition.DefineSync(
        "nav.nearest_point",
        "Projects a 3D point onto the nearest walkable NavMesh polygon.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["point"] = NumberArraySchema },
            required: ["point"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var mesh = ctx.App.World.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Mesh;
            if (mesh is null) return new JsonObject { ["found"] = false };
            var pt = PhysicsMethods.ReadVec3(p["point"], "point");
            var hit = mesh.NearestPoint(pt.X, pt.Y, pt.Z);
            if (hit is null) return new JsonObject { ["found"] = false };
            return new JsonObject
            {
                ["found"] = true,
                ["point"] = PhysicsMethods.FloatArray(hit.Value.X, hit.Value.Y, hit.Value.Z),
                ["polyIndex"] = hit.Value.PolyIndex,
            };
        });

    public static InspectionMethodDefinition StatsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "nav.stats",
        "Reports polygon and portal counts of the active baked NavMesh.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["baked"] = JsonSchemaValidator.BoolSchema(),
                ["polygons"] = JsonSchemaValidator.IntegerSchema(0),
                ["portals"] = JsonSchemaValidator.IntegerSchema(0),
                ["backend"] = JsonSchemaValidator.StringSchema(),
            },
            required: ["baked", "polygons", "portals", "backend"]),
        static (_, ctx) =>
        {
            var mesh = ctx.App.World.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Mesh;
            if (mesh is null)
            {
                return new JsonObject
                {
                    ["baked"] = false,
                    ["polygons"] = 0,
                    ["portals"] = 0,
                    ["backend"] = BackendName,
                };
            }
            return new JsonObject
            {
                ["baked"] = true,
                ["polygons"] = mesh.Polys.Count,
                ["portals"] = mesh.PortalCount,
                ["backend"] = BackendName,
            };
        });

    public static InspectionMethodDefinition PolygonsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "nav.polygons",
        "Returns the walkable axis-aligned polygon rectangles of the active baked NavMesh.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) =>
        {
            var arr = new JsonArray();
            var mesh = ctx.App.World.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Mesh;
            if (mesh is not null)
            {
                foreach (var poly in mesh.Polys)
                {
                    arr.Add((JsonNode?)new JsonObject
                    {
                        ["minX"] = (double)poly.MinX,
                        ["maxX"] = (double)poly.MaxX,
                        ["minZ"] = (double)poly.MinZ,
                        ["maxZ"] = (double)poly.MaxZ,
                        ["y"] = (double)poly.Y,
                    });
                }
            }
            return new JsonObject { ["polygons"] = arr };
        });

    public static InspectionMethodDefinition ClearMethod { get; } = InspectionMethodDefinition.DefineSync(
        "nav.clear",
        "Clears the active baked NavMesh.",
        InspectionEffect.Write,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["cleared"] = JsonSchemaValidator.BoolSchema() },
            required: ["cleared"]),
        static (_, ctx) =>
        {
            var store = ctx.App.World.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource);
            var had = store?.Mesh is not null;
            store?.Clear();
            return new JsonObject { ["cleared"] = had };
        });

    public static PluginDefinition Instance { get; } = new(
        Name,
        requires: [TransformPlugin.Instance, VolumePlugin.Instance],
        register:
        [
            NavResources.NavMeshResource,
            NavComponents.NavAgentState,
            NavComponents.NavAgent,
            PhysicsComponents.NavBoundsVolume,
            PhysicsComponents.NavModifierVolume,
            StepSystem,
            BakeMethod,
            FindPathMethod,
            NearestPointMethod,
            StatsMethod,
            PolygonsMethod,
            ClearMethod,
        ],
        finish: static (app, _) =>
        {
            // Order nav steering before physics sets only when PhysicsPlugin is present in this App.
            var sets = app.Added(SystemSetDefinition.Kind);
            var before = new List<string>(2);
            foreach (var s in sets)
            {
                if (string.Equals(s.Id, PhysicsPlugin.PhysicsVolumeSetId, StringComparison.Ordinal) ||
                    string.Equals(s.Id, PhysicsPlugin.PhysicsSetId, StringComparison.Ordinal))
                {
                    before.Add(s.Id);
                }
            }
            if (before.Count > 0)
            {
                app.Order(SystemDefinition.Kind, StepSystemId, new Anchors(Before: before));
            }
        },
        startSync: static (ctx, _) => ctx.World.InsertObjectResource(NavResources.NavMeshResource, new NavMeshStore()),
        disposeSync: static (ctx, _) => ctx.World.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Clear());
}
