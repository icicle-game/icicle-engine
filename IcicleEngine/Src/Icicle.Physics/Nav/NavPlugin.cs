using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Physics.Nav;

/// <summary>Steering status reported by <see cref="NavComponents.NavAgentState"/>.</summary>
public enum NavAgentStatus : uint
{
    /// <summary>The agent is not active.</summary>
    Idle = 0,
    /// <summary>It is on its way.</summary>
    Moving = 1,
    /// <summary>It is within its stopping distance of the target, or of the nearest place on the NavMesh for a target off it.</summary>
    Arrived = 2,
    /// <summary>No NavMesh is baked, or no path leads to the target.</summary>
    Unreachable = 3,
}

internal readonly record struct CachedAgentPath(
    NavMesh Mesh,
    Vector3 Start,
    Vector3 Target,
    Vector3[] Path,
    int WaypointIndex);

/// <summary>Runtime NavMesh resource holder inserted by <see cref="NavPlugin"/>.</summary>
public sealed class NavMeshStore : IResource<NavMeshStore>, IGoesBack
{
    static ResourceDefinition<NavMeshStore> IResource<NavMeshStore>.Definition => NavResources.NavMeshResource;

    internal readonly NavQueryScratch Scratch = new();
    internal readonly List<Entity> AgentEntities = [];
    internal readonly Dictionary<Entity, CachedAgentPath> PathCache = [];
    internal int PathSearches;
    private NavMesh? _mesh;

    /// <summary>Where agents can walk; null, and no agent finds a way, until the game bakes or sets it.</summary>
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

    // An agent keeps the path from where it set out, which is not the one it would find now.
    object IGoesBack.Capture() => (_mesh, PathCache.ToArray());

    void IGoesBack.GoBack(object image)
    {
        (_mesh, var paths) = ((NavMesh?, KeyValuePair<Entity, CachedAgentPath>[]))image;
        PathCache.Clear();
        foreach (var (entity, path) in paths) PathCache.Add(entity, path);
    }
}

/// <summary>How a <see cref="NavAgent"/> gets on. The navigation System writes it in every fixed update, and a Game only reads it.</summary>
[IcicleComponent("icicle.NavAgentState", Derived = true)]
public partial struct NavAgentState
{
    /// <summary>Whether the agent is off, on its way, there, or without a way to its target.</summary>
    public NavAgentStatus Status;
    /// <summary>What is left of the path to the target, without height; 0 when idle or unreachable.</summary>
    [IcicleField(Unit = "m")]
    public float RemainingDistance;
    /// <summary>Corner of the path in the world that the agent walks to; its target once it is there, its own position when idle or unreachable.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 NextWaypoint;
}

/// <summary>Walks a root Entity over the baked NavMesh, through its <see cref="CharacterMove"/> when it has one and by writing its Transform when not.</summary>
[IcicleComponent("icicle.NavAgent", Icon = "agent", Requires = [typeof(NavAgentState), typeof(Transform)])]
public partial struct NavAgent
{
    /// <summary>Where to walk, in the world. For a place off the NavMesh the agent walks to the nearest point of the mesh and has arrived there.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 Target;

    /// <summary>Walking speed.</summary>
    [IcicleField(Min = 0, Unit = "m/s")]
    public float Speed = 4f;

    /// <summary>Distance to <see cref="Target"/>, without height, at which the agent has arrived and stops.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float StoppingDistance = 0.25f;

    /// <summary>Whether the agent walks. Switched off, it stops its character once and then leaves the <see cref="CharacterMove"/> to the Game.</summary>
    [IcicleField(AsNumber = true)]
    public bool Active;
}

/// <summary>ECS Component definitions registered by <see cref="NavPlugin"/>.</summary>
public static class NavComponents
{
    public static ComponentDefinition<NavAgentState> NavAgentState => global::Icicle.Physics.Nav.NavAgentState.Definition;

    public static ComponentDefinition<NavAgent> NavAgent => global::Icicle.Physics.Nav.NavAgent.Definition;
}

/// <summary>ECS Resource definitions registered by <see cref="NavPlugin"/>.</summary>
public static class NavResources
{
    public static ResourceDefinition<NavMeshStore> NavMeshResource { get; } =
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
            foreach (var corner in body.Ground is { } ground ? Triangulate(ground) : Triangulate(body.Shape3D))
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
            case ColliderShapeKind.HeightField:
                return [];
            case ColliderShapeKind.Cylinder:
                return Turned(shape.Radius, [(0, -shape.HalfHeight), (shape.Radius, -shape.HalfHeight), (shape.Radius, shape.HalfHeight), (0, shape.HalfHeight)]);
            default:
                // A sphere is a capsule without a middle. Each half ends at the equator, so the middle joins two full rings.
                var middle = shape.Kind == ColliderShapeKind.Capsule ? shape.HalfHeight : 0f;
                var quarter = Segments(shape.Radius) / 4;
                (float, float) Ring(int i, float y)
                {
                    var (sin, cos) = SimMath.SinCos(MathF.PI / 2 * i / quarter);
                    return (shape.Radius * cos, shape.Radius * sin + y);
                }
                return Turned(shape.Radius,
                [
                    .. Enumerable.Range(-quarter, quarter + 1).Select(i => Ring(i, -middle)),
                    .. Enumerable.Range(0, quarter + 1).Select(i => Ring(i, middle)),
                ]);
        }
    }

    /// <summary>The two triangles of each square meter, cut as in <see cref="TerrainField.HeightAt"/>.</summary>
    private static IEnumerable<Vector3> Triangulate(TerrainField ground)
    {
        var half = ground.Size / 2;
        for (var z = -half; z < half; z++)
        for (var x = -half; x < half; x++)
        {
            Vector3 At(int dx, int dz) => new(x + dx, ground[x + dx, z + dz], z + dz);
            var (from, to) = (At(0, 0), At(1, 1));
            foreach (var corner in new[] { from, At(0, 1), to, from, to, At(1, 0) }) yield return corner;
        }
    }

    /// <summary>How many flat sides stand for a circle of this radius: a multiple of four, at most 128.</summary>
    private static int Segments(float radius)
    {
        var sides = MathF.PI / SimMath.Acos(1 - MathF.Min(RoundTolerance / MathF.Max(radius, RoundTolerance), 1));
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
                var (sin, cos) = SimMath.SinCos(2 * MathF.PI * (turn % sides) / sides);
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

    private static readonly ColumnField<Vector3> AgentTarget = NavComponents.NavAgent.Schema.Column<Vector3>("target");
    private static readonly ColumnField<float> AgentSpeed = NavComponents.NavAgent.Schema.Column<float>("speed");
    private static readonly ColumnField<float> AgentStoppingDistance = NavComponents.NavAgent.Schema.Column<float>("stoppingDistance");
    private static readonly ColumnField<uint> AgentActive = NavComponents.NavAgent.Schema.Column<uint>("active");

    private static readonly ColumnField<uint> StateStatus = NavComponents.NavAgentState.Schema.Column<uint>("status");
    private static readonly ColumnField<float> StateRemaining = NavComponents.NavAgentState.Schema.Column<float>("remainingDistance");
    private static readonly ColumnField<Vector3> StateNextWaypoint = NavComponents.NavAgentState.Schema.Column<Vector3>("nextWaypoint");

    private static readonly Comparer<Entity> ByRaw = Comparer<Entity>.Create(static (a, b) => a.Raw.CompareTo(b.Raw));

    private static float Hypot2(float x, float z) => MathF.Sqrt(x * x + z * z);

    private static void WriteAgentState(in ColumnView state, int row, NavAgentStatus status, float remaining, Vector3 waypoint)
    {
        state.Set(StateStatus, row, (uint)status);
        state.Set(StateRemaining, row, remaining);
        state.Set(StateNextWaypoint, row, waypoint);
    }

    private static void StopCharacter(in RowLocation at)
    {
        if (at.Chunk is null || !at.Chunk.TryGetColumn(PhysicsComponents.CharacterMove, out var move)) return;
        move.Set(PhysicsStep.CmVelocity, at.Row, new Vector3(0f, move.Get(PhysicsStep.CmVelocity, at.Row).Y, 0f));
    }

    /// <summary>The character stops in the Step that ends the walk; after that its velocity belongs to the game.</summary>
    private static void GiveUp(in ColumnView state, int row, NavAgentStatus status, Vector3 position, in RowLocation character)
    {
        if (state.Get(StateStatus, row) != (uint)status) StopCharacter(in character);
        WriteAgentState(in state, row, status, 0f, position);
    }

    /// <summary>
    /// Works out where agents can walk from the static Colliders that are there now, and lets every <see cref="NavAgent"/> use
    /// it: call it again when the level has changed. It throws when there are more than 2048 cells to a side, which is 512 m of the
    /// default ones: take larger cells, or lay a <c>NavBoundsVolume</c> around the part that agents walk in.
    /// </summary>
    public static NavMesh BakeFromWorld(World world, NavBakeParams? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        var tris = NavGeometry.CollectStaticColliderTriangles(world);
        var baked = NavMeshBaker.Bake(tris, parameters ?? new NavBakeParams());
        world.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Mesh = baked;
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

            var dt = ctx.Resource<FixedTimeData>("fixed").Step;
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

                var pos = tfCol.Get(PhysicsStep.TfTranslation, aRow);
                var target = agCol.Get(AgentTarget, aRow);
                var speed = agCol.Get(AgentSpeed, aRow);
                var stopDist = agCol.Get(AgentStoppingDistance, aRow);

                if (!moves.Locate(entity, ref mLoc)) mLoc = default;

                if (agCol.Get(AgentActive, aRow) == 0u)
                {
                    store.PathCache.Remove(entity);
                    GiveUp(in stCol, aRow, NavAgentStatus.Idle, pos, in mLoc);
                    continue;
                }

                var distToGoal = Hypot2(target.X - pos.X, target.Z - pos.Z);
                if (distToGoal <= stopDist)
                {
                    store.PathCache.Remove(entity);
                    WriteAgentState(stCol, aRow, NavAgentStatus.Arrived, distToGoal, target);
                    StopCharacter(in mLoc);
                    continue;
                }

                if (mesh is null || mesh.Polys.Count == 0)
                {
                    store.PathCache.Remove(entity);
                    GiveUp(in stCol, aRow, NavAgentStatus.Unreachable, pos, in mLoc);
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
                    GiveUp(in stCol, aRow, NavAgentStatus.Unreachable, pos, in mLoc);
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

                // The path of a target off the mesh ends at the nearest place on it.
                if (remaining <= stopDist)
                {
                    store.PathCache[entity] = new CachedAgentPath(mesh, pos, target, path, wpIdx);
                    WriteAgentState(stCol, aRow, NavAgentStatus.Arrived, remaining, path[^1]);
                    StopCharacter(in mLoc);
                    continue;
                }

                var dx = wp.X - pos.X;
                var dz = wp.Z - pos.Z;
                var len = Hypot2(dx, dz);
                // Never overshoot the waypoint in one step, or a fast agent flips back and forth across a corner.
                var moveSpeed = MathF.Min(speed, len / dt);
                var vx = len > 1e-5f ? (dx / len) * moveSpeed : 0f;
                var vz = len > 1e-5f ? (dz / len) * moveSpeed : 0f;

                var nextStart = pos;
                if (mLoc.Chunk is not null && mLoc.Chunk.TryGetColumn(PhysicsComponents.CharacterMove, out var moveCol))
                {
                    moveCol.Set(PhysicsStep.CmVelocity, mLoc.Row, new Vector3(vx, moveCol.Get(PhysicsStep.CmVelocity, mLoc.Row).Y, vz));
                    // The character moves after this system; expect it one step further along.
                    nextStart = new Vector3(pos.X + vx * dt, pos.Y, pos.Z + vz * dt);
                }
                else
                {
                    var stepDist = MathF.Min(len, speed * dt);
                    var nx = len > 1e-5f ? pos.X + (dx / len) * stepDist : pos.X;
                    var nz = len > 1e-5f ? pos.Z + (dz / len) * stepDist : pos.Z;
                    nextStart = new Vector3(nx, wp.Y, nz);
                    tfCol.Set(PhysicsStep.TfTranslation, aRow, nextStart);
                }

                store.PathCache[entity] = new CachedAgentPath(mesh, nextStart, target, path, wpIdx);
                WriteAgentState(stCol, aRow, NavAgentStatus.Moving, remaining, wp);
            }

            foreach (var key in store.PathCache.Keys)
            {
                if (entities.BinarySearch(key, ByRaw) < 0) store.PathCache.Remove(key);
            }
        }).MayLack(PhysicsComponents.CharacterMove); // Without physics an agent moves its Transform itself.

    private static readonly JsonObject NumberArraySchema = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.NumberSchema());
    private static readonly NavBakeParams BakeDefaults = new();

    public static InspectionMethodDefinition BakeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "nav.bake",
        "Bakes the World's static Colliders (filtered by Nav volumes) into the active NavMesh.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["cellSize"] = JsonSchemaValidator.NumberSchema().WithDefault(BakeDefaults.CellSize),
            ["agentRadius"] = JsonSchemaValidator.NumberSchema().WithDefault(BakeDefaults.AgentRadius),
            ["agentHeight"] = JsonSchemaValidator.NumberSchema().WithDefault(BakeDefaults.AgentHeight),
            ["maxClimb"] = JsonSchemaValidator.NumberSchema().WithDefault(BakeDefaults.MaxClimb),
            ["maxSlopeAngle"] = JsonSchemaValidator.NumberSchema().WithDefault(BakeDefaults.MaxSlopeRad),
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
            var settings = new NavBakeParams(
                CellSize: p.Float("cellSize"),
                AgentRadius: p.Float("agentRadius"),
                AgentHeight: p.Float("agentHeight"),
                MaxClimb: p.Float("maxClimb"),
                MaxSlopeRad: p.Float("maxSlopeAngle"));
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
                ["maxPoints"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 65536, ["default"] = 512 },
            },
            required: ["start", "goal"]),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["points"] = JsonSchemaValidator.ArraySchema(NumberArraySchema) },
            required: ["points"]),
        static (p, ctx) =>
        {
            var (start, goal) = (p.Floats("start", 3), p.Floats("goal", 3));
            var arr = new JsonArray();
            var mesh = ctx.App.World.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Mesh;
            if (mesh is not null)
            {
                foreach (var pt in mesh.FindPath(start[0], start[1], start[2], goal[0], goal[1], goal[2], p.Integer("maxPoints")))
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
            var point = p.Floats("point", 3);
            var hit = ctx.App.World.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Mesh?.NearestPoint(point[0], point[1], point[2]);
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
            store?.Mesh = null;
            return new JsonObject { ["cleared"] = had };
        });

    /// <summary>
    /// Moves every <see cref="NavAgent"/> to its target once the game has baked a NavMesh; a Project turns it on with
    /// <c>[plugins."icicle.nav"]</c> in <c>project.icicle</c>.
    /// </summary>
    public static PluginDefinition Instance { get; } = new(
        Name,
        icon: "agent",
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
        disposeSync: static (ctx, _) => ctx.World.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)?.Mesh = null);
}
