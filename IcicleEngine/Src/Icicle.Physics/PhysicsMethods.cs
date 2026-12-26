using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Physics;

/// <summary>AOT-safe <c>physics.*</c> JSON-RPC Inspection Methods registered by <see cref="PhysicsPlugin"/>.</summary>
public static class PhysicsMethods
{
    private static readonly JsonObject NumberArraySchema = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.NumberSchema());
    private static JsonObject DimSchema => JsonSchemaValidator.EnumSchema("3d", "2d").WithDefault("3d");
    private static JsonObject MaskSchema => new() { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = uint.MaxValue, ["default"] = PhysicsConstants.AllLayers };
    private static JsonObject ShapeSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["shape"] = JsonSchemaValidator.EnumSchema("box", "rect", "sphere", "capsule", "cylinder", "convexHull", "circle", "polygon", "polygon2d"),
            ["halfExtents"] = NumberArraySchema,
            ["radius"] = JsonSchemaValidator.NumberSchema().WithDefault(0.5),
            ["halfHeight"] = JsonSchemaValidator.NumberSchema().WithDefault(0.5),
            ["vertices"] = JsonSchemaValidator.ArraySchema(NumberArraySchema),
        },
        required: ["shape"]);

    private static JsonObject PoseSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["translation"] = NumberArraySchema,
            ["rotation"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.NumberSchema()).WithDefault(new JsonArray(0, 0, 0, 1)),
            ["angle"] = JsonSchemaValidator.NumberSchema().WithDefault(0),
        },
        required: ["translation"]);

    private static JsonObject HitSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["entity"] = FieldSchema.EntityRef.JsonSchema,
            ["distance"] = JsonSchemaValidator.NumberSchema(),
            ["point"] = NumberArraySchema,
            ["normal"] = NumberArraySchema,
        },
        required: ["entity", "distance", "point", "normal"]);

    private static JsonObject HitsResultSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["hits"] = JsonSchemaValidator.ArraySchema(HitSchema),
        },
        required: ["hits"]);

    private static JsonObject EntitiesResultSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["entities"] = JsonSchemaValidator.ArraySchema(FieldSchema.EntityRef.JsonSchema),
        },
        required: ["entities"]);

    private static JsonObject BodyResultSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["entity"] = FieldSchema.EntityRef.JsonSchema,
            ["handle"] = JsonSchemaValidator.IntegerSchema(0),
            ["sleeping"] = JsonSchemaValidator.BoolSchema(),
            ["mass"] = JsonSchemaValidator.NumberSchema(),
            ["translation"] = NumberArraySchema,
            ["rotation"] = NumberArraySchema,
            ["linear"] = NumberArraySchema,
            ["angular"] = NumberArraySchema,
        },
        required: ["entity", "handle", "sleeping", "mass", "translation", "rotation", "linear", "angular"]);

    private static IPhysicsQueries QueriesOf(App app)
    {
        if (app.Mode == AppMode.Edit)
        {
            throw new IcicleError(IcicleErrorCodes.BadState, "Physics methods do not run in Edit Mode.");
        }
        var pq = app.World.GetObjectResource<IPhysicsQueries>(PhysicsResources.Queries);
        if (pq is null)
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                "No physics Backend has started.",
                hint: $"Add a Plugin that provides {PhysicsContracts.BackendContractId}.");
        }
        return pq;
    }

    private static PhysicsQueryFilter ReadFilter(JsonFields p, World world) =>
        new((uint)p.Long("mask"), p.EntitiesOrNull(world, "exclude"));

    private static Vector2[] ReadPolygon2DVertices(JsonFields shape)
    {
        var corners = shape.FloatRows("vertices", 2);
        if (corners.Length < 3) throw shape.Invalid("vertices", "must have at least 3 vertices");
        Vector2[] vertices = [.. corners.Select(static v => new Vector2(v))];
        return QueryShape2D.SpansArea(vertices) ? vertices : throw shape.Invalid("vertices", "must not all lie on one line");
    }

    private static Vector3[] ReadConvexHullVertices(JsonFields shape)
    {
        var corners = shape.FloatRows("vertices", 3);
        if (corners.Length < 4) throw shape.Invalid("vertices", "must have at least 4 vertices");
        Vector3[] vertices = [.. corners.Select(static v => new Vector3(v))];
        return QueryShape.SpansVolume(vertices) ? vertices : throw shape.Invalid("vertices", "must not all lie in one plane");
    }

    private static QueryShape ReadShape3D(JsonFields s) => s.String("shape") switch
    {
        "box" => QueryShape.Box(s.FloatsOrNull("halfExtents", 3) is { } half ? new Vector3(half) : new Vector3(0.5f)),
        "sphere" => QueryShape.Sphere(s.Float("radius")),
        "capsule" => QueryShape.Capsule(s.Float("radius"), s.Float("halfHeight")),
        "cylinder" => QueryShape.Cylinder(s.Float("radius"), s.Float("halfHeight")),
        "convexHull" => QueryShape.ConvexHull(ReadConvexHullVertices(s)),
        _ => throw s.Invalid("shape", "must be one of box, sphere, capsule, cylinder, convexHull"),
    };

    private static QueryShape2D ReadShape2D(JsonFields s) => s.String("shape") switch
    {
        "circle" => QueryShape2D.Circle(s.Float("radius")),
        "box" or "rect" => QueryShape2D.Box(s.FloatsOrNull("halfExtents", 2) is { } half ? new Vector2(half) : new Vector2(0.5f)),
        "capsule" => QueryShape2D.Capsule(s.Float("radius"), s.Float("halfHeight")),
        "polygon" or "polygon2d" => QueryShape2D.Polygon(ReadPolygon2DVertices(s)),
        _ => throw s.Invalid("shape", "must be one of circle, box, capsule, polygon"),
    };

    private static QueryPose ReadPose3D(JsonFields pose) =>
        new(new Vector3(pose.Floats("translation", 3)), new Vector4(pose.Floats("rotation", 4)).AsQuaternion());

    private static QueryPose2D ReadPose2D(JsonFields pose) => new(new Vector2(pose.Floats("translation", 2)), pose.Float("angle"));

    internal static JsonArray FloatArray(params float[] values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create((double)v));
        return arr;
    }

    private static JsonObject HitToJson(in QueryHit h) => new()
    {
        ["entity"] = ValueCodec.EncodeEntityId(h.Entity),
        ["distance"] = (double)h.Distance,
        ["point"] = FloatArray(h.Point.X, h.Point.Y, h.Point.Z),
        ["normal"] = FloatArray(h.Normal.X, h.Normal.Y, h.Normal.Z),
    };

    private static JsonObject Hit2DToJson(in QueryHit2D h) => new()
    {
        ["entity"] = ValueCodec.EncodeEntityId(h.Entity),
        ["distance"] = (double)h.Distance,
        ["point"] = FloatArray(h.Point.X, h.Point.Y),
        ["normal"] = FloatArray(h.Normal.X, h.Normal.Y),
    };

    private static JsonObject BodyToJson(in PhysicsBodyInfo b) => new()
    {
        ["entity"] = ValueCodec.EncodeEntityId(b.Entity),
        ["handle"] = b.Handle,
        ["sleeping"] = b.Sleeping,
        ["mass"] = (double)b.Mass,
        ["translation"] = FloatArray(b.Translation.X, b.Translation.Y, b.Translation.Z),
        ["rotation"] = FloatArray(b.Rotation.X, b.Rotation.Y, b.Rotation.Z, b.Rotation.W),
        ["linear"] = FloatArray(b.Linear.X, b.Linear.Y, b.Linear.Z),
        ["angular"] = FloatArray(b.Angular.X, b.Angular.Y, b.Angular.Z),
    };

    private static JsonArray EntitiesToJson(ReadOnlySpan<Entity> entities)
    {
        var arr = new JsonArray();
        foreach (var e in entities) arr.Add((JsonNode?)ValueCodec.EncodeEntityId(e));
        return arr;
    }

    private static bool Is2D(JsonFields p) => p.String("dim") == "2d";

    public static InspectionMethodDefinition Raycast { get; } = InspectionMethodDefinition.DefineSync(
        "physics.raycast",
        "Casts a ray through the Physics World; gives the nearest hit, or with `all` every hit sorted by (distance, entity).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["dim"] = DimSchema,
                ["origin"] = NumberArraySchema,
                ["direction"] = NumberArraySchema,
                ["maxDistance"] = JsonSchemaValidator.NumberSchema(),
                ["all"] = JsonSchemaValidator.BoolSchema().WithDefault(false),
                ["mask"] = MaskSchema,
                ["exclude"] = JsonSchemaValidator.ArraySchema(ValueCodec.EntityRefSchema),
            },
            required: ["origin", "direction", "maxDistance"]),
        HitsResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var filter = ReadFilter(p, ctx.App.World);
            var maxDist = p.Float("maxDistance");
            var all = p.Bool("all");
            var arr = new JsonArray();
            if (Is2D(p))
            {
                var o = new Vector2(p.Floats("origin", 2));
                var d = new Vector2(p.Floats("direction", 2));
                if (all)
                {
                    foreach (var h in pq.RaycastAll2D(o, d, maxDist, filter)) arr.Add((JsonNode?)Hit2DToJson(in h));
                }
                else if (pq.Raycast2D(o, d, maxDist, filter) is { } single)
                {
                    arr.Add((JsonNode?)Hit2DToJson(in single));
                }
            }
            else
            {
                var o = new Vector3(p.Floats("origin", 3));
                var d = new Vector3(p.Floats("direction", 3));
                if (all)
                {
                    foreach (var h in pq.RaycastAll(o, d, maxDist, filter)) arr.Add((JsonNode?)HitToJson(in h));
                }
                else if (pq.Raycast(o, d, maxDist, filter) is { } single)
                {
                    arr.Add((JsonNode?)HitToJson(in single));
                }
            }
            return new JsonObject { ["hits"] = arr };
        });

    public static InspectionMethodDefinition ShapeCast { get; } = InspectionMethodDefinition.DefineSync(
        "physics.shape_cast",
        "Sweeps a convex shape through the Physics World; gives the first hit, if any.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["dim"] = DimSchema,
                ["shape"] = ShapeSchema,
                ["pose"] = PoseSchema,
                ["direction"] = NumberArraySchema,
                ["maxDistance"] = JsonSchemaValidator.NumberSchema(),
                ["mask"] = MaskSchema,
                ["exclude"] = JsonSchemaValidator.ArraySchema(ValueCodec.EntityRefSchema),
            },
            required: ["shape", "pose", "direction", "maxDistance"]),
        HitsResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var filter = ReadFilter(p, ctx.App.World);
            var maxDist = p.Float("maxDistance");
            var sObj = p.Object("shape");
            var pObj = p.Object("pose");
            var arr = new JsonArray();
            if (Is2D(p))
            {
                var s2 = ReadShape2D(sObj);
                var pose2 = ReadPose2D(pObj);
                var d2 = new Vector2(p.Floats("direction", 2));
                if (pq.ShapeCast2D(in s2, in pose2, d2, maxDist, filter) is { } hit)
                    arr.Add((JsonNode?)Hit2DToJson(in hit));
            }
            else
            {
                var s3 = ReadShape3D(sObj);
                var pose3 = ReadPose3D(pObj);
                var d3 = new Vector3(p.Floats("direction", 3));
                if (pq.ShapeCast(in s3, in pose3, d3, maxDist, filter) is { } hit)
                    arr.Add((JsonNode?)HitToJson(in hit));
            }
            return new JsonObject { ["hits"] = arr };
        });

    public static InspectionMethodDefinition Overlap { get; } = InspectionMethodDefinition.DefineSync(
        "physics.overlap",
        "Returns the Entities whose Colliders overlap a convex shape, in ascending Entity order.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["dim"] = DimSchema,
                ["shape"] = ShapeSchema,
                ["pose"] = PoseSchema,
                ["mask"] = MaskSchema,
                ["exclude"] = JsonSchemaValidator.ArraySchema(ValueCodec.EntityRefSchema),
            },
            required: ["shape", "pose"]),
        EntitiesResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var filter = ReadFilter(p, ctx.App.World);
            var sObj = p.Object("shape");
            var pObj = p.Object("pose");
            Entity[] entities;
            if (Is2D(p))
            {
                var s2 = ReadShape2D(sObj);
                var pose2 = ReadPose2D(pObj);
                entities = pq.OverlapShape2D(in s2, in pose2, filter);
            }
            else
            {
                var s3 = ReadShape3D(sObj);
                var pose3 = ReadPose3D(pObj);
                entities = pq.OverlapShape(in s3, in pose3, filter);
            }
            return new JsonObject { ["entities"] = EntitiesToJson(entities) };
        });

    public static InspectionMethodDefinition PointQuery { get; } = InspectionMethodDefinition.DefineSync(
        "physics.point_query",
        "Returns the Entities whose Colliders contain a point, in ascending Entity order.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["dim"] = DimSchema,
                ["point"] = NumberArraySchema,
                ["mask"] = MaskSchema,
                ["exclude"] = JsonSchemaValidator.ArraySchema(ValueCodec.EntityRefSchema),
            },
            required: ["point"]),
        EntitiesResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var filter = ReadFilter(p, ctx.App.World);
            var entities = Is2D(p)
                ? pq.OverlapPoint2D(new Vector2(p.Floats("point", 2)), filter)
                : pq.OverlapPoint(new Vector3(p.Floats("point", 3)), filter);
            return new JsonObject { ["entities"] = EntitiesToJson(entities) };
        });

    public static InspectionMethodDefinition Body { get; } = InspectionMethodDefinition.DefineSync(
        "physics.body",
        "Describes an Entity's RigidBody as held by the Physics World: handle, sleep, mass, pose, and velocity.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema },
            required: ["entity"]),
        BodyResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var entity = p.Entity(ctx.App.World, "entity");
            var info = pq.GetBody(entity)
                ?? throw new IcicleError(
                    IcicleErrorCodes.BadState,
                    $"Entity {entity} has no body in the Physics World.",
                    hint: "A RigidBody needs a Transform and a Collider and must be a root Entity.");
            return BodyToJson(in info);
        });

    public static InspectionMethodDefinition Bodies { get; } = InspectionMethodDefinition.DefineSync(
        "physics.bodies",
        "Lists every RigidBody currently resident in the Physics World in ascending Entity order.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["bodies"] = JsonSchemaValidator.ArraySchema(BodyResultSchema) },
            required: ["bodies"]),
        static (_, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var arr = new JsonArray();
            foreach (var b in pq.GetBodies()) arr.Add((JsonNode?)BodyToJson(in b));
            return new JsonObject { ["bodies"] = arr };
        });

    public static InspectionMethodDefinition Stats { get; } = InspectionMethodDefinition.DefineSync(
        "physics.stats",
        "Reports counts of bodies, active bodies, reported contacts, dropped events, heap bytes, build, workers, characters, and joints.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["bodies"] = JsonSchemaValidator.IntegerSchema(0),
                ["activeBodies"] = JsonSchemaValidator.IntegerSchema(0),
                ["contacts"] = JsonSchemaValidator.IntegerSchema(0),
                ["droppedEvents"] = JsonSchemaValidator.IntegerSchema(0),
                ["heapBytes"] = JsonSchemaValidator.IntegerSchema(0),
                ["build"] = JsonSchemaValidator.StringSchema(),
                ["workerThreads"] = JsonSchemaValidator.IntegerSchema(0),
                ["characters"] = JsonSchemaValidator.IntegerSchema(0),
                ["joints"] = JsonSchemaValidator.IntegerSchema(0),
            },
            required: ["bodies", "activeBodies", "contacts", "droppedEvents", "heapBytes", "build", "workerThreads"]),
        static (_, ctx) =>
        {
            var st = QueriesOf(ctx.App).GetStats();
            return new JsonObject
            {
                ["bodies"] = st.Bodies,
                ["activeBodies"] = st.ActiveBodies,
                ["contacts"] = st.Contacts,
                ["droppedEvents"] = st.DroppedEvents,
                ["heapBytes"] = st.HeapBytes,
                ["build"] = st.Build,
                ["workerThreads"] = st.WorkerThreads,
                ["characters"] = st.Characters,
                ["joints"] = st.Joints,
            };
        });

    public static InspectionMethodDefinition Discover { get; } = InspectionMethodDefinition.DefineSync(
        "physics.discover",
        "Describes the active physics Backend contract, build mode, supported shapes, joints, and physics.* RPC methods.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var pw = ctx.App.World.GetObjectResource<IPhysicsWorld>(PhysicsResources.World);
            var st = pq.GetStats();
            return new JsonObject
            {
                ["backend"] = pw?.BackendId ?? "unknown",
                ["contract"] = PhysicsContracts.BackendContractId,
                ["build"] = st.Build,
                ["workerThreads"] = st.WorkerThreads,
                ["shapes3d"] = JsonUtil.StringArray(["box", "sphere", "capsule", "cylinder", "convexHull"]),
                ["shapes2d"] = JsonUtil.StringArray(["circle", "box", "capsule", "polygon"]),
                ["joints"] = JsonUtil.StringArray(["fixed", "point", "distance", "hinge", "slider"]),
                ["methods"] = JsonUtil.StringArray([
                    "physics.bodies",
                    "physics.body",
                    "physics.discover",
                    "physics.overlap",
                    "physics.point_query",
                    "physics.raycast",
                    "physics.shape_cast",
                    "physics.stats",
                ]),
            };
        });

    public static IReadOnlyList<InspectionMethodDefinition> All { get; } =
    [
        Raycast,
        ShapeCast,
        Overlap,
        PointQuery,
        Body,
        Bodies,
        Stats,
        Discover,
    ];
}
