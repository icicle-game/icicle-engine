using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

[Flags]
public enum VolumeFlags : uint
{
    None = 0,
    Enabled = 1,
    Unbound = 2,
}

[Flags]
public enum TriggerVolumeFlags : uint
{
    None = 0,
    Once = 1,
}

/// <summary>Snapshot of an <c>icicle.Volume</c> component for SDF/weight evaluation.</summary>
public readonly record struct VolumeData(
    string Shape,
    Vector3 HalfExtents,
    float Radius,
    float HalfHeight,
    int Priority,
    float BlendRadius,
    float Weight,
    uint Channel,
    uint Flags)
{
    public bool IsEnabled => (Flags & (uint)VolumeFlags.Enabled) != 0u;
    public bool IsUnbound => (Flags & (uint)VolumeFlags.Unbound) != 0u;

    public static VolumeData FromRecord(IReadOnlyDictionary<string, object?> rec)
    {
        var he = (float[])rec["halfExtents"]!;
        return new VolumeData(
            (string)rec["shape"]!,
            new Vector3(he[0], he[1], he[2]),
            (float)rec["radius"]!,
            (float)rec["halfHeight"]!,
            (int)rec["priority"]!,
            (float)rec["blendRadius"]!,
            (float)rec["weight"]!,
            (uint)rec["channel"]!,
            (uint)rec["flags"]!);
    }
}

public sealed record ActiveVolume(
    Entity Entity,
    VolumeData Volume,
    float[] Matrix,
    double Distance,
    double Weight);

public readonly record struct VolumeOverlap(Entity Volume, Entity Target, uint Channel);

/// <summary>Composable spatial volume components (<c>box</c>, <c>sphere</c>, Y-axis <c>capsule</c>).</summary>
public static class VolumeComponents
{
    public static IReadOnlyList<string> Shapes { get; } = ["box", "sphere", "capsule"];

    public static ComponentDefinition Volume { get; } = ComponentDefinition.Define(
        "icicle.Volume",
        ComponentSchema.Create(
            ("shape", FieldSchema.EnumOf("box", "sphere", "capsule")),
            ("halfExtents", FieldSchema.Vec3f.Default(new[] { 1f, 1f, 1f }).Unit("m")),
            ("radius", FieldSchema.F32.Default(1f).Unit("m").Bounds(min: 0)),
            ("halfHeight", FieldSchema.F32.Default(1f).Unit("m").Bounds(min: 0)),
            ("priority", FieldSchema.I32.Default(0)),
            ("blendRadius", FieldSchema.F32.Default(0f).Unit("m").Bounds(min: 0)),
            ("weight", FieldSchema.F32.Default(1f).Slider(0, 1)),
            ("channel", FieldSchema.U32.Default(1u)),
            ("flags", FieldSchema.U32.Default((uint)VolumeFlags.Enabled))),
        requires: [CoreComponents.Transform],
        track: true);

    public static ComponentDefinition VolumeTarget { get; } = ComponentDefinition.Define(
        "icicle.VolumeTarget",
        ComponentSchema.Create(("mask", FieldSchema.U32.Default(0xFFFF_FFFFu))),
        requires: [CoreComponents.Transform]);

    public static ComponentDefinition TriggerVolume { get; } = ComponentDefinition.Define(
        "icicle.TriggerVolume",
        ComponentSchema.Create(
            ("filterMask", FieldSchema.U32.Default(0xFFFF_FFFFu)),
            ("flags", FieldSchema.U32.Default(0u)),
            ("cooldown", FieldSchema.F32.Default(0f).Unit("s").Bounds(min: 0))),
        requires: [Volume]);

    public static ComponentDefinition KillVolume { get; } = ComponentDefinition.Define(
        "icicle.KillVolume",
        ComponentSchema.Create(
            ("filterMask", FieldSchema.U32.Default(0xFFFF_FFFFu)),
            ("damagePerSecond", FieldSchema.F32.Default(0f).Bounds(min: 0))),
        requires: [Volume]);
}

/// <summary>Deterministic overlap and hazard messages emitted by <see cref="VolumePlugin"/>.</summary>
public static class VolumeMessages
{
    private static ComponentSchema OverlapSchema() => ComponentSchema.Create(
        ("volume", FieldSchema.EntityRef),
        ("target", FieldSchema.EntityRef),
        ("channel", FieldSchema.U32));

    public static MessageDefinition Entered { get; } = MessageDefinition.Define("icicle.VolumeEntered", OverlapSchema());
    public static MessageDefinition Stayed { get; } = MessageDefinition.Define("icicle.VolumeStayed", OverlapSchema());
    public static MessageDefinition Exited { get; } = MessageDefinition.Define("icicle.VolumeExited", OverlapSchema());
    public static MessageDefinition Hazard { get; } = MessageDefinition.Define(
        "icicle.VolumeHazard",
        ComponentSchema.Create(
            ("volume", FieldSchema.EntityRef),
            ("target", FieldSchema.EntityRef),
            ("damage", FieldSchema.F32),
            ("lethal", FieldSchema.U32)));
}

/// <summary>Transient overlap tracking state held by <see cref="VolumePlugin"/>.</summary>
public sealed class VolumeOverlapState
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<VolumeOverlapState>("icicle.VolumeOverlapState", state: false);

    public double Elapsed { get; set; }
    public Dictionary<(Entity Volume, Entity Target), VolumeOverlap> Active { get; } = [];
    public HashSet<Entity> FiredOnce { get; } = [];
    public Dictionary<(Entity Volume, Entity Target), double> LastEnter { get; } = [];
}

/// <summary>World-meter signed distance, smoothstep blend weight, AABB, and active volume queries.</summary>
public static class VolumeMath
{
    private const double Eps = 1e-8;
    private static readonly float[] Identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];

    private static double Hypot3(double x, double y, double z) =>
        Math.Sqrt(x * x + y * y + z * z);

    /// <summary>
    /// World-meter signed distance from <paramref name="point"/> to <paramref name="volume"/> placed by
    /// row-major 3x4 <paramref name="matrix"/> (supports rotation and non-uniform scale).
    /// Negative inside, 0 on boundary, positive outside, <c>+Infinity</c> on degenerate scale.
    /// </summary>
    public static double EvaluateVolumeSdf(Vector3 point, ReadOnlySpan<float> matrix, in VolumeData volume)
    {
        if (matrix.Length < 12) return double.PositiveInfinity;
        double m0 = matrix[0], m1 = matrix[1], m2 = matrix[2], tx = matrix[3];
        double m4 = matrix[4], m5 = matrix[5], m6 = matrix[6], ty = matrix[7];
        double m8 = matrix[8], m9 = matrix[9], m10 = matrix[10], tz = matrix[11];

        var sx = Hypot3(m0, m4, m8);
        var sy = Hypot3(m1, m5, m9);
        var sz = Hypot3(m2, m6, m10);
        if (sx <= Eps || sy <= Eps || sz <= Eps) return double.PositiveInfinity;

        double dx = point.X - tx, dy = point.Y - ty, dz = point.Z - tz;
        var lx = dx * (m0 / sx) + dy * (m4 / sx) + dz * (m8 / sx);
        var ly = dx * (m1 / sy) + dy * (m5 / sy) + dz * (m9 / sy);
        var lz = dx * (m2 / sz) + dy * (m6 / sz) + dz * (m10 / sz);

        if (volume.Shape == "box")
        {
            var hx = Math.Max(0.0, volume.HalfExtents.X) * sx;
            var hy = Math.Max(0.0, volume.HalfExtents.Y) * sy;
            var hz = Math.Max(0.0, volume.HalfExtents.Z) * sz;
            var qx = Math.Abs(lx) - hx;
            var qy = Math.Abs(ly) - hy;
            var qz = Math.Abs(lz) - hz;
            var outside = Hypot3(Math.Max(qx, 0.0), Math.Max(qy, 0.0), Math.Max(qz, 0.0));
            var inside = Math.Min(Math.Max(qx, Math.Max(qy, qz)), 0.0);
            return outside + inside;
        }

        if (volume.Shape == "sphere")
        {
            var r = Math.Max(0.0, volume.Radius);
            if (r <= Eps) return Hypot3(lx, ly, lz);
            var rx = r * sx;
            var ry = r * sy;
            var rz = r * sz;
            if (Math.Abs(rx - ry) <= 1e-6 && Math.Abs(rx - rz) <= 1e-6)
                return Hypot3(lx, ly, lz) - rx;
            // IQ ellipsoid approximate signed distance in world meters.
            var k0 = Hypot3(lx / rx, ly / ry, lz / rz);
            if (k0 <= Eps) return -Math.Min(rx, Math.Min(ry, rz));
            var k1 = Hypot3(lx / (rx * rx), ly / (ry * ry), lz / (rz * rz));
            return (k0 * (k0 - 1.0)) / Math.Max(k1, Eps);
        }

        // Y-axis capsule.
        var cr = Math.Max(0.0, volume.Radius) * Math.Max(sx, sz);
        var hh = Math.Max(0.0, volume.HalfHeight) * sy;
        var cy = Math.Clamp(ly, -hh, hh);
        return Hypot3(lx, ly - cy, lz) - cr;
    }

    public static double SignedDistanceToVolume(Vector3 point, ReadOnlySpan<float> matrix, in VolumeData volume) =>
        EvaluateVolumeSdf(point, matrix, volume);

    /// <summary>Evaluates cubic smoothstep blend weight in <c>[0, 1]</c> across <c>(0, blendRadius)</c>.</summary>
    public static double EvaluateVolumeWeight(Vector3 point, ReadOnlySpan<float> matrix, in VolumeData volume)
    {
        if (!volume.IsEnabled) return 0.0;
        var w = Math.Clamp((double)volume.Weight, 0.0, 1.0);
        if (w <= 0.0) return 0.0;
        if (volume.IsUnbound) return w;
        var dist = EvaluateVolumeSdf(point, matrix, volume);
        if (dist <= 0.0) return w;
        if (volume.BlendRadius <= 0f || dist >= volume.BlendRadius) return 0.0;
        var t = 1.0 - dist / volume.BlendRadius;
        return w * t * t * (3.0 - 2.0 * t);
    }

    /// <summary>Tight world-space AABB <c>(minX, minY, minZ, maxX, maxY, maxZ)</c> enclosing a bounded volume.</summary>
    public static float[] VolumeWorldAabb(ReadOnlySpan<float> matrix, in VolumeData volume)
    {
        var tx = matrix[3];
        var ty = matrix[7];
        var tz = matrix[11];
        var hx = volume.Shape == "box" ? MathF.Max(0f, volume.HalfExtents.X) : MathF.Max(0f, volume.Radius);
        var hy = volume.Shape == "box"
            ? MathF.Max(0f, volume.HalfExtents.Y)
            : volume.Shape == "sphere"
                ? MathF.Max(0f, volume.Radius)
                : MathF.Max(0f, volume.HalfHeight) + MathF.Max(0f, volume.Radius);
        var hz = volume.Shape == "box" ? MathF.Max(0f, volume.HalfExtents.Z) : MathF.Max(0f, volume.Radius);

        var ex = MathF.Abs(matrix[0]) * hx + MathF.Abs(matrix[1]) * hy + MathF.Abs(matrix[2]) * hz;
        var ey = MathF.Abs(matrix[4]) * hx + MathF.Abs(matrix[5]) * hy + MathF.Abs(matrix[6]) * hz;
        var ez = MathF.Abs(matrix[8]) * hx + MathF.Abs(matrix[9]) * hy + MathF.Abs(matrix[10]) * hz;
        return [tx - ex, ty - ey, tz - ez, tx + ex, ty + ey, tz + ez];
    }

    public static float[] MatrixOf(World world, Entity entity)
    {
        var gt = world.Get(entity, CoreComponents.GlobalTransform);
        if (gt is not null)
        {
            var m = (float[])gt["matrix"]!;
            for (var i = 0; i < 12; i++)
            {
                if (m[i] != 0f) return (float[])m.Clone();
            }
        }
        var tf = world.Get(entity, CoreComponents.Transform);
        if (tf is not null)
        {
            var tr = (float[])tf["translation"]!;
            var rot = (float[])tf["rotation"]!;
            var sc = (float[])tf["scale"]!;
            return TransformMath.GlobalMatrix(new TransformData(
                new Vector3(tr[0], tr[1], tr[2]),
                new Vector4(rot[0], rot[1], rot[2], rot[3]),
                new Vector3(sc[0], sc[1], sc[2])));
        }
        return (float[])Identity.Clone();
    }

    internal static float[] MatrixFromCursor(RowCursor row)
    {
        var m = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
        for (var i = 0; i < 12; i++)
        {
            if (m[i] != 0f) return m;
        }
        var tr = row.GetField<float[]>(CoreComponents.Transform, "translation");
        var rot = row.GetField<float[]>(CoreComponents.Transform, "rotation");
        var sc = row.GetField<float[]>(CoreComponents.Transform, "scale");
        return TransformMath.GlobalMatrix(new TransformData(
            new Vector3(tr[0], tr[1], tr[2]),
            new Vector4(rot[0], rot[1], rot[2], rot[3]),
            new Vector3(sc[0], sc[1], sc[2])));
    }

    public static IReadOnlyList<Entity> SortedEntitiesWith(World world, ComponentDefinition component)
    {
        var list = new List<Entity>();
        foreach (var arch in world.Archetypes)
        {
            if (!arch.Has(component)) continue;
            foreach (var chunk in arch.Chunks)
            {
                foreach (var e in chunk.Entities) list.Add(e);
            }
        }
        list.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));
        return list;
    }

    /// <summary>Collects all enabled volumes with <c>weight &gt; 0</c> at <paramref name="point"/>, sorted by <c>(priority asc, entity asc)</c>.</summary>
    public static IReadOnlyList<ActiveVolume> CollectActiveVolumes(
        World world,
        Vector3 point,
        uint? channelMask = null,
        bool includeUnbound = true,
        Func<Entity, VolumeData, bool>? predicate = null)
    {
        var active = new List<ActiveVolume>();
        foreach (var e in SortedEntitiesWith(world, VolumeComponents.Volume))
        {
            var rec = world.Get(e, VolumeComponents.Volume);
            if (rec is null) continue;
            var vol = VolumeData.FromRecord(rec);
            if (!vol.IsEnabled) continue;
            if (vol.IsUnbound && !includeUnbound) continue;
            if (channelMask.HasValue && (vol.Channel & channelMask.Value) == 0u) continue;
            if (predicate is not null && !predicate(e, vol)) continue;
            var mat = MatrixOf(world, e);
            var weight = EvaluateVolumeWeight(point, mat, vol);
            if (weight <= 0.0) continue;
            var dist = vol.IsUnbound ? double.NegativeInfinity : EvaluateVolumeSdf(point, mat, vol);
            active.Add(new ActiveVolume(e, vol, mat, dist, weight));
        }
        active.Sort(static (a, b) =>
        {
            var cmp = a.Volume.Priority.CompareTo(b.Volume.Priority);
            return cmp != 0 ? cmp : a.Entity.Raw.CompareTo(b.Entity.Raw);
        });
        return active;
    }
}

/// <summary>Registers <c>icicle.Volume</c>, <c>TriggerVolume</c>, <c>KillVolume</c>, overlap messages, update system, and read-only <c>volume.*</c> RPCs.</summary>
public static class VolumePlugin
{
    public const string VolumeSetId = "icicle.volume";
    public const string UpdateSystemId = "icicle.volume.update";

    private static readonly HashSet<string> BaseComponentIds = new(StringComparer.Ordinal)
    {
        "icicle.Volume",
        "icicle.Transform",
        "icicle.GlobalTransform",
        "icicle.ChildOf",
        "icicle.Children",
        "icicle.Name",
        "icicle.Visibility",
        "icicle.InheritedVisibility",
        "icicle.EditorMetadata",
    };

    public static SystemSetDefinition VolumeSet { get; } = new(
        VolumeSetId,
        new Anchors(After: [TransformPlugin.TransformSetId]));

    public static SystemDefinition UpdateSystem { get; } = SystemDefinition.Define(
        UpdateSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [VolumeSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["state"] = SystemParam.Res(VolumeOverlapState.Resource),
            ["targets"] = SystemParam.Query([QueryTerm.Read(VolumeComponents.VolumeTarget), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Read(CoreComponents.Transform)]),
            ["triggers"] = SystemParam.Query([QueryTerm.Read(VolumeComponents.TriggerVolume), QueryTerm.Read(VolumeComponents.Volume), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Read(CoreComponents.Transform)]),
            ["kills"] = SystemParam.Query([QueryTerm.Read(VolumeComponents.KillVolume), QueryTerm.Read(VolumeComponents.Volume), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Read(CoreComponents.Transform)]),
            ["entered"] = SystemParam.WriteMessages(VolumeMessages.Entered),
            ["stayed"] = SystemParam.WriteMessages(VolumeMessages.Stayed),
            ["exited"] = SystemParam.WriteMessages(VolumeMessages.Exited),
            ["hazard"] = SystemParam.WriteMessages(VolumeMessages.Hazard),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<VolumeOverlapState>("state");
            var dt = (float)ctx.ReadResource("time")["dt"]!;
            state.Elapsed += dt;

            var targets = new List<(Entity Entity, uint Mask, Vector3 Pos)>();
            ctx.Query("targets").ForEach((e, row) =>
            {
                var m = VolumeMath.MatrixFromCursor(row);
                var mask = row.GetField<uint>(VolumeComponents.VolumeTarget, "mask");
                targets.Add((e, mask, new Vector3(m[3], m[7], m[11])));
            });
            targets.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));

            var triggers = new List<(Entity Entity, uint FilterMask, uint Flags, float Cooldown, VolumeData Vol, float[] Mat)>();
            ctx.Query("triggers").ForEach((e, row) =>
            {
                var tRec = row.Read(VolumeComponents.TriggerVolume)!;
                var vRec = row.Read(VolumeComponents.Volume)!;
                triggers.Add((e, (uint)tRec["filterMask"]!, (uint)tRec["flags"]!, (float)tRec["cooldown"]!, VolumeData.FromRecord(vRec), VolumeMath.MatrixFromCursor(row)));
            });
            triggers.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));

            var liveTriggers = triggers.Select(static t => t.Entity).ToHashSet();
            state.FiredOnce.RemoveWhere(e => !liveTriggers.Contains(e));

            var nextActive = new Dictionary<(Entity, Entity), VolumeOverlap>();
            var enters = new List<VolumeOverlap>();
            var stays = new List<VolumeOverlap>();

            foreach (var (ve, filterMask, trigFlags, cooldown, vol, mat) in triggers)
            {
                if (!vol.IsEnabled) continue;
                var once = (trigFlags & (uint)TriggerVolumeFlags.Once) != 0u;
                foreach (var (te, tMask, tPos) in targets)
                {
                    if ((tMask & filterMask) == 0u) continue;
                    var inside = vol.IsUnbound || VolumeMath.EvaluateVolumeSdf(tPos, mat, vol) <= 0.0;
                    if (!inside) continue;
                    var key = (ve, te);
                    var msg = new VolumeOverlap(ve, te, vol.Channel);
                    if (state.Active.ContainsKey(key))
                    {
                        nextActive[key] = msg;
                        stays.Add(msg);
                        continue;
                    }
                    if (once && state.FiredOnce.Contains(ve)) continue;
                    if (cooldown > 0f && state.LastEnter.TryGetValue(key, out var prev) && state.Elapsed - prev < cooldown)
                        continue;
                    nextActive[key] = msg;
                    state.LastEnter[key] = state.Elapsed;
                    if (once) state.FiredOnce.Add(ve);
                    enters.Add(msg);
                }
            }

            var exits = new List<VolumeOverlap>();
            foreach (var (k, prev) in state.Active)
            {
                if (!nextActive.ContainsKey(k)) exits.Add(prev);
            }
            exits.Sort(static (a, b) =>
            {
                var cmp = a.Volume.Raw.CompareTo(b.Volume.Raw);
                return cmp != 0 ? cmp : a.Target.Raw.CompareTo(b.Target.Raw);
            });

            state.Active.Clear();
            foreach (var (k, v) in nextActive) state.Active[k] = v;
            foreach (var k in state.LastEnter.Keys.Where(k => !liveTriggers.Contains(k.Volume)).ToArray())
                state.LastEnter.Remove(k);

            var enteredWriter = ctx.MessagesWriter("entered");
            var stayedWriter = ctx.MessagesWriter("stayed");
            var exitedWriter = ctx.MessagesWriter("exited");
            foreach (var m in enters) enteredWriter.Write(("volume", m.Volume), ("target", m.Target), ("channel", m.Channel));
            foreach (var m in stays) stayedWriter.Write(("volume", m.Volume), ("target", m.Target), ("channel", m.Channel));
            foreach (var m in exits) exitedWriter.Write(("volume", m.Volume), ("target", m.Target), ("channel", m.Channel));

            var kills = new List<(Entity Entity, uint FilterMask, float Dps, VolumeData Vol, float[] Mat)>();
            ctx.Query("kills").ForEach((e, row) =>
            {
                var kRec = row.Read(VolumeComponents.KillVolume)!;
                var vRec = row.Read(VolumeComponents.Volume)!;
                kills.Add((e, (uint)kRec["filterMask"]!, (float)kRec["damagePerSecond"]!, VolumeData.FromRecord(vRec), VolumeMath.MatrixFromCursor(row)));
            });
            kills.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));

            var hazardWriter = ctx.MessagesWriter("hazard");
            foreach (var (ke, filterMask, dps, vol, mat) in kills)
            {
                if (!vol.IsEnabled) continue;
                var lethal = dps <= 0f ? 1u : 0u;
                var dmg = lethal == 1u ? 0f : dps * dt;
                foreach (var (te, tMask, tPos) in targets)
                {
                    if ((tMask & filterMask) == 0u) continue;
                    if (vol.IsUnbound || VolumeMath.EvaluateVolumeSdf(tPos, mat, vol) <= 0.0)
                    {
                        hazardWriter.Write(("volume", ke), ("target", te), ("damage", dmg), ("lethal", lethal));
                    }
                }
            }
        });

    private static string[] DomainKindsOf(World world, Entity e)
    {
        if (!world.TryLocate(e, out var arch, out _, out _)) return [];
        return arch.Components
            .Select(static c => c.Id)
            .Where(static id => !BaseComponentIds.Contains(id))
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();
    }

    private static Vector3 ReadVec3(JsonNode? node)
    {
        var arr = (JsonArray)node!;
        return new Vector3(
            (float)arr[0]!.GetValue<double>(),
            (float)arr[1]!.GetValue<double>(),
            (float)arr[2]!.GetValue<double>());
    }

    private static JsonArray FloatArray(ReadOnlySpan<float> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create((double)v));
        return arr;
    }

    private static JsonObject Vec3Schema => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "number" },
        ["minItems"] = 3,
        ["maxItems"] = 3,
    };

    private static JsonObject EntityRefSchema => new()
    {
        ["anyOf"] = new JsonArray(
            new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            new JsonObject { ["type"] = "string" }),
    };

    public static InspectionMethodDefinition ListMethod { get; } = InspectionMethodDefinition.DefineSync(
        "volume.list",
        "Lists every Volume Entity in deterministic Entity order with dimensions, world matrix, and domain component ids.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) =>
        {
            var arr = new JsonArray();
            foreach (var e in VolumeMath.SortedEntitiesWith(ctx.App.World, VolumeComponents.Volume))
            {
                var rec = ctx.App.World.Get(e, VolumeComponents.Volume);
                if (rec is null) continue;
                var v = VolumeData.FromRecord(rec);
                arr.Add((JsonNode?)new JsonObject
                {
                    ["entity"] = e.Raw,
                    ["shape"] = v.Shape,
                    ["halfExtents"] = FloatArray([v.HalfExtents.X, v.HalfExtents.Y, v.HalfExtents.Z]),
                    ["radius"] = (double)v.Radius,
                    ["halfHeight"] = (double)v.HalfHeight,
                    ["priority"] = v.Priority,
                    ["blendRadius"] = (double)v.BlendRadius,
                    ["weight"] = (double)v.Weight,
                    ["channel"] = v.Channel,
                    ["enabled"] = v.IsEnabled,
                    ["unbound"] = v.IsUnbound,
                    ["matrix"] = FloatArray(VolumeMath.MatrixOf(ctx.App.World, e)),
                    ["kinds"] = JsonUtil.StringArray(DomainKindsOf(ctx.App.World, e)),
                });
            }
            return new JsonObject { ["volumes"] = arr };
        });

    public static InspectionMethodDefinition QueryPointMethod { get; } = InspectionMethodDefinition.DefineSync(
        "volume.query_point",
        "Returns enabled Volumes affecting a world-space point, sorted by ascending (priority, entity).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["point"] = Vec3Schema,
                ["channelMask"] = JsonSchemaValidator.IntegerSchema(0),
                ["includeUnbound"] = JsonSchemaValidator.BoolSchema(),
            },
            required: ["point"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var pt = ReadVec3(p["point"]);
            uint? mask = JsonSchemaValidator.TryGetInt64(p["channelMask"], out var m) ? (uint)m : null;
            var includeUnbound = !JsonSchemaValidator.TryGetBool(p["includeUnbound"], out var iu) || iu;
            var active = VolumeMath.CollectActiveVolumes(ctx.App.World, pt, mask, includeUnbound);
            var arr = new JsonArray();
            foreach (var a in active)
            {
                arr.Add((JsonNode?)new JsonObject
                {
                    ["entity"] = a.Entity.Raw,
                    ["priority"] = a.Volume.Priority,
                    ["channel"] = a.Volume.Channel,
                    ["distance"] = double.IsFinite(a.Distance) ? JsonValue.Create(a.Distance) : null,
                    ["weight"] = a.Weight,
                    ["unbound"] = a.Volume.IsUnbound,
                    ["kinds"] = JsonUtil.StringArray(DomainKindsOf(ctx.App.World, a.Entity)),
                });
            }
            return new JsonObject { ["volumes"] = arr };
        });

    public static InspectionMethodDefinition OverlapsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "volume.overlaps",
        "Returns active TriggerVolume / VolumeTarget overlaps from the last Step, sorted by (volume, target).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["volume"] = EntityRefSchema,
            ["target"] = EntityRefSchema,
        }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            Entity? fVol = p.ContainsKey("volume") && p["volume"] is not null ? ValueCodec.ResolveEntity(ctx.App.World, p["volume"], "volume") : null;
            Entity? fTgt = p.ContainsKey("target") && p["target"] is not null ? ValueCodec.ResolveEntity(ctx.App.World, p["target"], "target") : null;
            var state = ctx.App.World.GetObjectResource<VolumeOverlapState>(VolumeOverlapState.Resource);
            var list = new List<VolumeOverlap>();
            if (state is not null)
            {
                foreach (var ov in state.Active.Values)
                {
                    if (fVol.HasValue && ov.Volume != fVol.Value) continue;
                    if (fTgt.HasValue && ov.Target != fTgt.Value) continue;
                    list.Add(ov);
                }
            }
            list.Sort(static (a, b) =>
            {
                var cmp = a.Volume.Raw.CompareTo(b.Volume.Raw);
                return cmp != 0 ? cmp : a.Target.Raw.CompareTo(b.Target.Raw);
            });
            var arr = new JsonArray();
            foreach (var ov in list)
            {
                arr.Add((JsonNode?)new JsonObject
                {
                    ["volume"] = ov.Volume.Raw,
                    ["target"] = ov.Target.Raw,
                    ["channel"] = ov.Channel,
                });
            }
            return new JsonObject { ["overlaps"] = arr };
        });

    public static InspectionMethodDefinition EvaluateMethod { get; } = InspectionMethodDefinition.DefineSync(
        "volume.evaluate",
        "Evaluates signed distance and smoothstep blend weight of a single Volume Entity at a world-space point.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
                ["point"] = Vec3Schema,
            },
            required: ["entity", "point"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var e = ValueCodec.ResolveEntity(ctx.App.World, p["entity"], "entity");
            var rec = ctx.App.World.Get(e, VolumeComponents.Volume)
                ?? throw IcicleError.InvalidParams("entity", "Entity does not have an icicle.Volume Component");
            var vol = VolumeData.FromRecord(rec);
            var pt = ReadVec3(p["point"]);
            var mat = VolumeMath.MatrixOf(ctx.App.World, e);
            var dist = vol.IsUnbound ? double.NegativeInfinity : VolumeMath.EvaluateVolumeSdf(pt, mat, vol);
            return new JsonObject
            {
                ["entity"] = e.Raw,
                ["distance"] = double.IsFinite(dist) ? JsonValue.Create(dist) : null,
                ["inside"] = vol.IsEnabled && (vol.IsUnbound || dist <= 0.0),
                ["weight"] = VolumeMath.EvaluateVolumeWeight(pt, mat, vol),
                ["enabled"] = vol.IsEnabled,
                ["unbound"] = vol.IsUnbound,
            };
        });

    public static PluginDefinition Instance { get; } = new(
        "icicle.volume",
        requires: [TransformPlugin.Instance],
        register:
        [
            VolumeComponents.Volume,
            VolumeComponents.VolumeTarget,
            VolumeComponents.TriggerVolume,
            VolumeComponents.KillVolume,
            VolumeMessages.Entered,
            VolumeMessages.Stayed,
            VolumeMessages.Exited,
            VolumeMessages.Hazard,
            VolumeOverlapState.Resource,
            VolumeSet,
            ListMethod,
            QueryPointMethod,
            OverlapsMethod,
            EvaluateMethod,
            UpdateSystem,
        ],
        startSync: static (ctx, _) => ctx.World.InsertObjectResource(VolumeOverlapState.Resource, new VolumeOverlapState()));
}
