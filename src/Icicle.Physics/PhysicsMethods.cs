using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Physics;

/// <summary>AOT-safe <c>physics.*</c> JSON-RPC Inspection Methods registered by <see cref="PhysicsPlugin"/>.</summary>
public static class PhysicsMethods
{
    private static readonly JsonObject NumberArraySchema = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.NumberSchema());
    private static readonly JsonObject DimSchema = JsonSchemaValidator.EnumSchema("3d", "2d");
    private static readonly JsonObject EntityRefSchema = new()
    {
        ["anyOf"] = new JsonArray(
            new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            new JsonObject { ["type"] = "string" }),
    };

    private static JsonObject ShapeSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["shape"] = JsonSchemaValidator.EnumSchema("box", "rect", "sphere", "capsule", "cylinder", "convexHull", "circle", "polygon", "polygon2d"),
            ["halfExtents"] = NumberArraySchema,
            ["radius"] = JsonSchemaValidator.NumberSchema(),
            ["halfHeight"] = JsonSchemaValidator.NumberSchema(),
            ["vertices"] = JsonSchemaValidator.ArraySchema(NumberArraySchema),
        },
        required: ["shape"]);

    private static JsonObject PoseSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["translation"] = NumberArraySchema,
            ["rotation"] = NumberArraySchema,
            ["angle"] = JsonSchemaValidator.NumberSchema(),
        },
        required: ["translation"]);

    private static JsonObject HitSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["entity"] = JsonSchemaValidator.IntegerSchema(0),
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
            ["entities"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.IntegerSchema(0)),
        },
        required: ["entities"]);

    private static JsonObject BodyResultSchema => JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["entity"] = JsonSchemaValidator.IntegerSchema(0),
            ["handle"] = JsonSchemaValidator.IntegerSchema(0),
            ["sleeping"] = JsonSchemaValidator.BoolSchema(),
            ["mass"] = JsonSchemaValidator.NumberSchema(),
            ["translation"] = NumberArraySchema,
            ["rotation"] = NumberArraySchema,
            ["linear"] = NumberArraySchema,
            ["angular"] = NumberArraySchema,
        },
        required: ["entity", "handle", "sleeping", "mass", "translation", "rotation", "linear", "angular"]);

    internal static bool TryGetString(JsonNode? node, out string value)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) { value = s; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.String)
            {
                value = el.GetString()!;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    internal static bool TryGetBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) { value = b; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = el.GetBoolean();
                return true;
            }
        }
        value = false;
        return false;
    }

    internal static bool TryGetDouble(JsonNode? node, out double value)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) { value = d; return true; }
            if (v.TryGetValue<float>(out var f) && float.IsFinite(f)) { value = f; return true; }
            if (v.TryGetValue<long>(out var l)) { value = l; return true; }
            if (v.TryGetValue<int>(out var i)) { value = i; return true; }
            if (v.TryGetValue<uint>(out var u)) { value = u; return true; }
            if (v.TryGetValue<ulong>(out var ul)) { value = ul; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var ed) && double.IsFinite(ed))
            {
                value = ed;
                return true;
            }
        }
        value = 0.0;
        return false;
    }

    internal static bool TryGetInt64(JsonNode? node, out long value)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) { value = l; return true; }
            if (v.TryGetValue<int>(out var i)) { value = i; return true; }
            if (v.TryGetValue<uint>(out var u)) { value = u; return true; }
            if (v.TryGetValue<ulong>(out var ul) && ul <= (ulong)long.MaxValue) { value = (long)ul; return true; }
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Truncate(d) == d && d >= long.MinValue && d <= long.MaxValue)
            {
                value = (long)d;
                return true;
            }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var elL))
            {
                value = elL;
                return true;
            }
        }
        value = 0;
        return false;
    }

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

    private static Vector2 ReadVec2(JsonNode? node, string path)
    {
        if (node is not JsonArray arr || arr.Count != 2 ||
            !TryGetDouble(arr[0], out var x) || !TryGetDouble(arr[1], out var y))
        {
            throw IcicleError.InvalidParams(path, "must have 2 numbers");
        }
        return new Vector2((float)x, (float)y);
    }

    internal static Vector3 ReadVec3(JsonNode? node, string path)
    {
        if (node is not JsonArray arr || arr.Count != 3 ||
            !TryGetDouble(arr[0], out var x) || !TryGetDouble(arr[1], out var y) || !TryGetDouble(arr[2], out var z))
        {
            throw IcicleError.InvalidParams(path, "must have 3 numbers");
        }
        return new Vector3((float)x, (float)y, (float)z);
    }

    private static Quaternion ReadQuat(JsonNode? node, string path)
    {
        if (node is not JsonArray arr || arr.Count != 4 ||
            !TryGetDouble(arr[0], out var x) || !TryGetDouble(arr[1], out var y) ||
            !TryGetDouble(arr[2], out var z) || !TryGetDouble(arr[3], out var w))
        {
            throw IcicleError.InvalidParams(path, "must have 4 numbers");
        }
        return new Quaternion((float)x, (float)y, (float)z, (float)w);
    }

    private static PhysicsQueryFilter ReadFilter(JsonObject p, World world)
    {
        var mask = TryGetInt64(p["mask"], out var m) ? unchecked((uint)m) : PhysicsConstants.AllLayers;
        if (p["exclude"] is not JsonArray exArr) return new PhysicsQueryFilter(mask, null);
        var excluded = new Entity[exArr.Count];
        for (var i = 0; i < exArr.Count; i++)
        {
            excluded[i] = ValueCodec.ResolveEntity(world, exArr[i], $"exclude[{i}]");
        }
        return new PhysicsQueryFilter(mask, excluded);
    }

    private static Vector2[] ReadPolygon2DVertices(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count < 3)
            throw IcicleError.InvalidParams("shape.vertices", "must have at least 3 vertices");
        var corners = new Vector2[arr.Count];
        for (var i = 0; i < arr.Count; i++)
        {
            corners[i] = ReadVec2(arr[i], $"shape.vertices[{i}]");
        }
        var p0 = corners[0];
        var hasArea = false;
        for (var i = 1; i < corners.Length && !hasArea; i++)
        {
            var ax = corners[i].X - p0.X;
            var ay = corners[i].Y - p0.Y;
            for (var j = i + 1; j < corners.Length; j++)
            {
                if (MathF.Abs(ax * (corners[j].Y - p0.Y) - ay * (corners[j].X - p0.X)) > 1e-6f)
                {
                    hasArea = true;
                    break;
                }
            }
        }
        if (!hasArea) throw IcicleError.InvalidParams("shape.vertices", "must not all lie on one line");
        return corners;
    }

    private static Vector3[] ReadConvexHullVertices(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count < 4)
            throw IcicleError.InvalidParams("shape.vertices", "must have at least 4 vertices");
        var pts = new Vector3[arr.Count];
        for (var i = 0; i < arr.Count; i++)
        {
            pts[i] = ReadVec3(arr[i], $"shape.vertices[{i}]");
        }
        var p0 = pts[0];
        var hasVol = false;
        for (var i = 1; i < pts.Length && !hasVol; i++)
        {
            var a = pts[i] - p0;
            for (var j = i + 1; j < pts.Length && !hasVol; j++)
            {
                var cross = Vector3.Cross(a, pts[j] - p0);
                if (cross.LengthSquared() < 1e-10f) continue;
                for (var k = j + 1; k < pts.Length; k++)
                {
                    if (MathF.Abs(Vector3.Dot(cross, pts[k] - p0)) > 1e-7f)
                    {
                        hasVol = true;
                        break;
                    }
                }
            }
        }
        if (!hasVol) throw IcicleError.InvalidParams("shape.vertices", "must not all lie in one plane");
        return pts;
    }

    private static QueryShape ReadShape3D(JsonObject s)
    {
        TryGetString(s["shape"], out var kind);
        var radius = TryGetDouble(s["radius"], out var r) ? (float)r : 0.5f;
        var halfHeight = TryGetDouble(s["halfHeight"], out var hh) ? (float)hh : 0.5f;
        return kind switch
        {
            "box" => QueryShape.Box(s["halfExtents"] is null ? new Vector3(0.5f) : ReadVec3(s["halfExtents"], "shape.halfExtents")),
            "sphere" => QueryShape.Sphere(radius),
            "capsule" => QueryShape.Capsule(radius, halfHeight),
            "cylinder" => QueryShape.Cylinder(radius, halfHeight),
            "convexHull" => QueryShape.ConvexHull(ReadConvexHullVertices(s["vertices"])),
            _ => throw IcicleError.InvalidParams("shape.shape", "must be one of box, sphere, capsule, cylinder, convexHull"),
        };
    }

    private static QueryShape2D ReadShape2D(JsonObject s)
    {
        TryGetString(s["shape"], out var kind);
        var radius = TryGetDouble(s["radius"], out var r) ? (float)r : 0.5f;
        var halfHeight = TryGetDouble(s["halfHeight"], out var hh) ? (float)hh : 0.5f;
        return kind switch
        {
            "circle" => QueryShape2D.Circle(radius),
            "box" or "rect" => QueryShape2D.Box(s["halfExtents"] is null ? new Vector2(0.5f) : ReadVec2(s["halfExtents"], "shape.halfExtents")),
            "capsule" => QueryShape2D.Capsule(radius, halfHeight),
            "polygon" or "polygon2d" => QueryShape2D.Polygon(ReadPolygon2DVertices(s["vertices"])),
            _ => throw IcicleError.InvalidParams("shape.shape", "must be one of circle, box, capsule, polygon"),
        };
    }

    private static QueryPose ReadPose3D(JsonObject p) =>
        new(
            ReadVec3(p["translation"], "pose.translation"),
            p["rotation"] is null ? Quaternion.Identity : ReadQuat(p["rotation"], "pose.rotation"));

    private static QueryPose2D ReadPose2D(JsonObject p) =>
        new(
            ReadVec2(p["translation"], "pose.translation"),
            TryGetDouble(p["angle"], out var a) ? (float)a : 0f);

    internal static JsonArray FloatArray(params float[] values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create((double)v));
        return arr;
    }

    private static JsonObject HitToJson(in QueryHit h) => new()
    {
        ["entity"] = h.Entity.Raw,
        ["distance"] = (double)h.Distance,
        ["point"] = FloatArray(h.Point.X, h.Point.Y, h.Point.Z),
        ["normal"] = FloatArray(h.Normal.X, h.Normal.Y, h.Normal.Z),
    };

    private static JsonObject Hit2DToJson(in QueryHit2D h) => new()
    {
        ["entity"] = h.Entity.Raw,
        ["distance"] = (double)h.Distance,
        ["point"] = FloatArray(h.Point.X, h.Point.Y),
        ["normal"] = FloatArray(h.Normal.X, h.Normal.Y),
    };

    private static JsonObject BodyToJson(in PhysicsBodyInfo b) => new()
    {
        ["entity"] = b.Entity.Raw,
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
        foreach (var e in entities) arr.Add((JsonNode?)JsonValue.Create(e.Raw));
        return arr;
    }

    private static bool Is2D(JsonObject p) =>
        TryGetString(p["dim"], out var d) && string.Equals(d, "2d", StringComparison.Ordinal);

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
                ["all"] = JsonSchemaValidator.BoolSchema(),
                ["mask"] = JsonSchemaValidator.IntegerSchema(0),
                ["exclude"] = JsonSchemaValidator.ArraySchema(EntityRefSchema),
            },
            required: ["origin", "direction", "maxDistance"]),
        HitsResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var filter = ReadFilter(p, ctx.App.World);
            var maxDist = TryGetDouble(p["maxDistance"], out var md) ? (float)md : 0f;
            var all = TryGetBool(p["all"], out var a) && a;
            var arr = new JsonArray();
            if (Is2D(p))
            {
                var o = ReadVec2(p["origin"], "origin");
                var d = ReadVec2(p["direction"], "direction");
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
                var o = ReadVec3(p["origin"], "origin");
                var d = ReadVec3(p["direction"], "direction");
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
                ["mask"] = JsonSchemaValidator.IntegerSchema(0),
                ["exclude"] = JsonSchemaValidator.ArraySchema(EntityRefSchema),
            },
            required: ["shape", "pose", "direction", "maxDistance"]),
        HitsResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var filter = ReadFilter(p, ctx.App.World);
            var maxDist = TryGetDouble(p["maxDistance"], out var md) ? (float)md : 0f;
            var sObj = (JsonObject)p["shape"]!;
            var pObj = (JsonObject)p["pose"]!;
            var arr = new JsonArray();
            if (Is2D(p))
            {
                var s2 = ReadShape2D(sObj);
                var pose2 = ReadPose2D(pObj);
                var d2 = ReadVec2(p["direction"], "direction");
                if (pq.ShapeCast2D(in s2, in pose2, d2, maxDist, filter) is { } hit)
                    arr.Add((JsonNode?)Hit2DToJson(in hit));
            }
            else
            {
                var s3 = ReadShape3D(sObj);
                var pose3 = ReadPose3D(pObj);
                var d3 = ReadVec3(p["direction"], "direction");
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
                ["mask"] = JsonSchemaValidator.IntegerSchema(0),
                ["exclude"] = JsonSchemaValidator.ArraySchema(EntityRefSchema),
            },
            required: ["shape", "pose"]),
        EntitiesResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var filter = ReadFilter(p, ctx.App.World);
            var sObj = (JsonObject)p["shape"]!;
            var pObj = (JsonObject)p["pose"]!;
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
                ["mask"] = JsonSchemaValidator.IntegerSchema(0),
                ["exclude"] = JsonSchemaValidator.ArraySchema(EntityRefSchema),
            },
            required: ["point"]),
        EntitiesResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var filter = ReadFilter(p, ctx.App.World);
            var entities = Is2D(p)
                ? pq.OverlapPoint2D(ReadVec2(p["point"], "point"), filter)
                : pq.OverlapPoint(ReadVec3(p["point"], "point"), filter);
            return new JsonObject { ["entities"] = EntitiesToJson(entities) };
        });

    public static InspectionMethodDefinition Body { get; } = InspectionMethodDefinition.DefineSync(
        "physics.body",
        "Describes an Entity's RigidBody as held by the Physics World: handle, sleep, mass, pose, and velocity.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = EntityRefSchema },
            required: ["entity"]),
        BodyResultSchema,
        static (p, ctx) =>
        {
            var pq = QueriesOf(ctx.App);
            var entity = ValueCodec.ResolveEntity(ctx.App.World, p["entity"], "entity");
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
