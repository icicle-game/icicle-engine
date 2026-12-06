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
    private static Vector3 ApplyLocalTransform(Vector3 p, IReadOnlyDictionary<string, object?> tf)
    {
        var sc = (float[])tf["scale"]!;
        var rot = (float[])tf["rotation"]!;
        var tr = (float[])tf["translation"]!;
        var scaled = new Vector3(p.X * sc[0], p.Y * sc[1], p.Z * sc[2]);
        var q = new Quaternion(rot[0], rot[1], rot[2], rot[3]);
        return Vector3.Transform(scaled, q) + new Vector3(tr[0], tr[1], tr[2]);
    }

    private static Vector3 ToWorldPoint(World world, Entity entity, Vector3 local)
    {
        var cur = entity;
        var pt = local;
        while (world.Alive(cur))
        {
            var tf = world.Get(cur, CoreComponents.Transform);
            if (tf is not null) pt = ApplyLocalTransform(pt, tf);
            var parentRec = world.Get(cur, CoreComponents.ChildOf);
            if (parentRec is null) break;
            var parent = (Entity)parentRec["parent"]!;
            if (parent.IsNone || parent == cur) break;
            cur = parent;
        }
        return pt;
    }

    private static void PushQuad(List<float> dst, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        dst.Add(a.X); dst.Add(a.Y); dst.Add(a.Z);
        dst.Add(b.X); dst.Add(b.Y); dst.Add(b.Z);
        dst.Add(c.X); dst.Add(c.Y); dst.Add(c.Z);

        dst.Add(a.X); dst.Add(a.Y); dst.Add(a.Z);
        dst.Add(c.X); dst.Add(c.Y); dst.Add(c.Z);
        dst.Add(d.X); dst.Add(d.Y); dst.Add(d.Z);
    }

    /// <summary>Collects world-space triangles from all static non-sensor 3D colliders in ascending Entity order.</summary>
    public static float[] CollectStaticColliderTriangles(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        var entities = new List<Entity>();
        foreach (var arch in world.Archetypes)
        {
            if (!arch.Has(PhysicsComponents.RigidBody) ||
                !arch.Has(PhysicsComponents.Collider) ||
                !arch.Has(CoreComponents.Transform))
            {
                continue;
            }
            foreach (var chunk in arch.Chunks)
            {
                foreach (var e in chunk.Entities) entities.Add(e);
            }
        }
        entities.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));

        var tris = new List<float>(entities.Count * 12 * 9);
        foreach (var entity in entities)
        {
            var rb = world.Get(entity, PhysicsComponents.RigidBody);
            var col = world.Get(entity, PhysicsComponents.Collider);
            if (rb is null || col is null) continue;
            if (!string.Equals((string)rb["kind"]!, "static", StringComparison.Ordinal)) continue;
            if ((((uint)col["flags"]!) & (uint)ColliderFlags.Sensor) != 0u) continue;

            var shape = (string)col["shape"]!;
            Vector3 minLocal;
            Vector3 maxLocal;
            if (string.Equals(shape, "convexHull", StringComparison.Ordinal))
            {
                var verts = world.GetObject<Vector3[]>(entity, PhysicsComponents.ConvexHull);
                if (verts is null || verts.Length == 0) continue;
                minLocal = verts[0];
                maxLocal = verts[0];
                for (var i = 1; i < verts.Length; i++)
                {
                    minLocal = Vector3.Min(minLocal, verts[i]);
                    maxLocal = Vector3.Max(maxLocal, verts[i]);
                }
            }
            else
            {
                float hx, hy, hz;
                if (string.Equals(shape, "box", StringComparison.Ordinal))
                {
                    var he = (float[])col["halfExtents"]!;
                    hx = he[0]; hy = he[1]; hz = he[2];
                }
                else if (string.Equals(shape, "sphere", StringComparison.Ordinal))
                {
                    var r = (float)col["radius"]!;
                    hx = hy = hz = r;
                }
                else
                {
                    var r = (float)col["radius"]!;
                    var hh = (float)col["halfHeight"]!;
                    hx = hz = r;
                    hy = hh + (string.Equals(shape, "capsule", StringComparison.Ordinal) ? r : 0f);
                }
                minLocal = new Vector3(-hx, -hy, -hz);
                maxLocal = new Vector3(hx, hy, hz);
            }

            var v000 = ToWorldPoint(world, entity, new Vector3(minLocal.X, minLocal.Y, minLocal.Z));
            var v100 = ToWorldPoint(world, entity, new Vector3(maxLocal.X, minLocal.Y, minLocal.Z));
            var v110 = ToWorldPoint(world, entity, new Vector3(maxLocal.X, maxLocal.Y, minLocal.Z));
            var v010 = ToWorldPoint(world, entity, new Vector3(minLocal.X, maxLocal.Y, minLocal.Z));
            var v001 = ToWorldPoint(world, entity, new Vector3(minLocal.X, minLocal.Y, maxLocal.Z));
            var v101 = ToWorldPoint(world, entity, new Vector3(maxLocal.X, minLocal.Y, maxLocal.Z));
            var v111 = ToWorldPoint(world, entity, new Vector3(maxLocal.X, maxLocal.Y, maxLocal.Z));
            var v011 = ToWorldPoint(world, entity, new Vector3(minLocal.X, maxLocal.Y, maxLocal.Z));

            // +Y top (CCW looking from +Y -> normal = +Y)
            PushQuad(tris, v010, v011, v111, v110);
            // -Y bottom
            PushQuad(tris, v000, v100, v101, v001);
            // +X right
            PushQuad(tris, v100, v110, v111, v101);
            // -X left
            PushQuad(tris, v000, v001, v011, v010);
            // +Z front
            PushQuad(tris, v001, v101, v111, v011);
            // -Z back
            PushQuad(tris, v000, v010, v110, v100);
        }

        return PhysicsVolumes.FilterNavTrianglesByVolumes(world, tris.ToArray());
    }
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
