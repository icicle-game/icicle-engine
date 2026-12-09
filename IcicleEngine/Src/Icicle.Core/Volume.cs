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

    internal readonly record struct TriggerEntry(Entity Entity, uint FilterMask, uint Flags, float Cooldown, VolumeData Vol, float[] Mat);
    internal readonly record struct KillEntry(Entity Entity, uint FilterMask, float Dps, VolumeData Vol, float[] Mat);

    public double Elapsed { get; set; }
    public Dictionary<(Entity Volume, Entity Target), VolumeOverlap> Active { get; private set; } = [];
    public HashSet<Entity> FiredOnce { get; } = [];
    public Dictionary<(Entity Volume, Entity Target), double> LastEnter { get; } = [];

    internal Dictionary<(Entity Volume, Entity Target), VolumeOverlap> NextActive = [];
    internal readonly List<(Entity Entity, uint Mask, Vector3 Pos)> TargetsScratch = [];
    internal readonly List<TriggerEntry> TriggersScratch = [];
    internal readonly List<KillEntry> KillsScratch = [];
    internal readonly HashSet<Entity> LiveTriggersScratch = [];
    internal readonly List<VolumeOverlap> EntersScratch = [];
    internal readonly List<VolumeOverlap> StaysScratch = [];
    internal readonly List<VolumeOverlap> ExitsScratch = [];
    internal readonly List<(Entity Volume, Entity Target)> StaleLastEnterScratch = [];
    internal readonly List<float[]> MatrixPool = [];

    internal void SwapActive()
    {
        (Active, NextActive) = (NextActive, Active);
        NextActive.Clear();
    }

    internal float[] RentMatrix(int slot)
    {
        while (MatrixPool.Count <= slot) MatrixPool.Add(new float[12]);
        return MatrixPool[slot];
    }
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

    private static readonly int VolShapeOff = VolumeComponents.Volume.Schema.GetField("shape").WordOffset;
    private static readonly int VolHeOff = VolumeComponents.Volume.Schema.GetField("halfExtents").WordOffset;
    private static readonly uint[] VolHeMask = VolumeComponents.Volume.Schema.GetField("halfExtents").Field.Mask!;
    private static readonly int VolRadiusOff = VolumeComponents.Volume.Schema.GetField("radius").WordOffset;
    private static readonly uint VolRadiusMask = VolumeComponents.Volume.Schema.GetField("radius").Field.Mask![0];
    private static readonly int VolHalfHeightOff = VolumeComponents.Volume.Schema.GetField("halfHeight").WordOffset;
    private static readonly uint VolHalfHeightMask = VolumeComponents.Volume.Schema.GetField("halfHeight").Field.Mask![0];
    private static readonly int VolPriorityOff = VolumeComponents.Volume.Schema.GetField("priority").WordOffset;
    private static readonly int VolBlendOff = VolumeComponents.Volume.Schema.GetField("blendRadius").WordOffset;
    private static readonly int VolWeightOff = VolumeComponents.Volume.Schema.GetField("weight").WordOffset;
    private static readonly uint VolWeightMask = VolumeComponents.Volume.Schema.GetField("weight").Field.Mask![0];
    private static readonly int VolChannelOff = VolumeComponents.Volume.Schema.GetField("channel").WordOffset;
    private static readonly uint VolChannelMask = VolumeComponents.Volume.Schema.GetField("channel").Field.Mask![0];
    private static readonly int VolFlagsOff = VolumeComponents.Volume.Schema.GetField("flags").WordOffset;
    private static readonly uint VolFlagsMask = VolumeComponents.Volume.Schema.GetField("flags").Field.Mask![0];

    private static readonly int TargetMaskOff = VolumeComponents.VolumeTarget.Schema.GetField("mask").WordOffset;
    private static readonly uint TargetMaskDefault = VolumeComponents.VolumeTarget.Schema.GetField("mask").Field.Mask![0];

    private static readonly int TrigFilterOff = VolumeComponents.TriggerVolume.Schema.GetField("filterMask").WordOffset;
    private static readonly uint TrigFilterMask = VolumeComponents.TriggerVolume.Schema.GetField("filterMask").Field.Mask![0];
    private static readonly int TrigFlagsOff = VolumeComponents.TriggerVolume.Schema.GetField("flags").WordOffset;
    private static readonly int TrigCooldownOff = VolumeComponents.TriggerVolume.Schema.GetField("cooldown").WordOffset;

    private static readonly int KillFilterOff = VolumeComponents.KillVolume.Schema.GetField("filterMask").WordOffset;
    private static readonly uint KillFilterMask = VolumeComponents.KillVolume.Schema.GetField("filterMask").Field.Mask![0];
    private static readonly int KillDpsOff = VolumeComponents.KillVolume.Schema.GetField("damagePerSecond").WordOffset;

    private static readonly uint TfRotWMask = CoreComponents.Transform.Schema.GetField("rotation").Field.Mask![3];
    private static readonly uint[] TfScaleMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask!;

    internal static VolumeData ReadVolumeData(ReadOnlySpan<uint> words, ReadOnlySpan<float> floats, int baseW)
    {
        var shapeIdx = words[baseW + VolShapeOff];
        var shape = shapeIdx < (uint)VolumeComponents.Shapes.Count ? VolumeComponents.Shapes[(int)shapeIdx] : "box";
        return new VolumeData(
            shape,
            new Vector3(
                BitConverter.UInt32BitsToSingle(words[baseW + VolHeOff] ^ VolHeMask[0]),
                BitConverter.UInt32BitsToSingle(words[baseW + VolHeOff + 1] ^ VolHeMask[1]),
                BitConverter.UInt32BitsToSingle(words[baseW + VolHeOff + 2] ^ VolHeMask[2])),
            BitConverter.UInt32BitsToSingle(words[baseW + VolRadiusOff] ^ VolRadiusMask),
            BitConverter.UInt32BitsToSingle(words[baseW + VolHalfHeightOff] ^ VolHalfHeightMask),
            unchecked((int)words[baseW + VolPriorityOff]),
            floats[baseW + VolBlendOff],
            BitConverter.UInt32BitsToSingle(words[baseW + VolWeightOff] ^ VolWeightMask),
            words[baseW + VolChannelOff] ^ VolChannelMask,
            words[baseW + VolFlagsOff] ^ VolFlagsMask);
    }

    internal static void ReadMatrixInto(ReadOnlySpan<float> gtFloats, int gtBase, ReadOnlySpan<uint> tfWords, ReadOnlySpan<float> tfFloats, int tfBase, Span<float> dst)
    {
        var nonZero = false;
        for (var i = 0; i < 12; i++)
        {
            var v = gtFloats[gtBase + i];
            dst[i] = v;
            if (v != 0f) nonZero = true;
        }
        if (nonZero) return;

        var x = tfFloats[tfBase + 4];
        var y = tfFloats[tfBase + 5];
        var z = tfFloats[tfBase + 6];
        var w = BitConverter.UInt32BitsToSingle(tfWords[tfBase + 7] ^ TfRotWMask);
        var sx = BitConverter.UInt32BitsToSingle(tfWords[tfBase + 8] ^ TfScaleMask[0]);
        var sy = BitConverter.UInt32BitsToSingle(tfWords[tfBase + 9] ^ TfScaleMask[1]);
        var sz = BitConverter.UInt32BitsToSingle(tfWords[tfBase + 10] ^ TfScaleMask[2]);
        float xx = x * x, yy = y * y, zz = z * z;
        float xy = x * y, xz = x * z, yz = y * z;
        float wx = w * x, wy = w * y, wz = w * z;
        dst[0] = (1f - 2f * (yy + zz)) * sx;
        dst[1] = (2f * (xy - wz)) * sy;
        dst[2] = (2f * (xz + wy)) * sz;
        dst[3] = tfFloats[tfBase];
        dst[4] = (2f * (xy + wz)) * sx;
        dst[5] = (1f - 2f * (xx + zz)) * sy;
        dst[6] = (2f * (yz - wx)) * sz;
        dst[7] = tfFloats[tfBase + 1];
        dst[8] = (2f * (xz - wy)) * sx;
        dst[9] = (2f * (yz + wx)) * sy;
        dst[10] = (1f - 2f * (xx + yy)) * sz;
        dst[11] = tfFloats[tfBase + 2];
    }

    public static SystemSetDefinition VolumeSet { get; } = new(
        VolumeSetId,
        new Anchors(After: [TransformPlugin.TransformSetId, TransformPlugin.PoseSetId]));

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
            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            state.Elapsed += dt;

            var triggersQ = ctx.Query("triggers");
            var killsQ = ctx.Query("kills");
            var hasTriggers = triggersQ.Any();
            var hasKills = killsQ.Any();
            if (!hasTriggers && !hasKills &&
                state.Active.Count == 0 && state.FiredOnce.Count == 0 && state.LastEnter.Count == 0)
            {
                return;
            }

            var targets = state.TargetsScratch;
            targets.Clear();
            ctx.Query("targets").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VolumeComponents.VolumeTarget, out var vtCol) ||
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    return;
                var vtWords = vtCol.Words; var vtStride = vtCol.StrideWords;
                var gtFloats = gtCol.Floats; var gtStride = gtCol.StrideWords;
                var tfWords = tfCol.Words; var tfFloats = tfCol.Floats; var tfStride = tfCol.StrideWords;
                var entities = chunk.Entities;
                Span<float> mat = stackalloc float[12];
                for (var row = from; row < to; row++)
                {
                    ReadMatrixInto(gtFloats, row * gtStride, tfWords, tfFloats, row * tfStride, mat);
                    var mask = vtWords[row * vtStride + TargetMaskOff] ^ TargetMaskDefault;
                    targets.Add((entities[row], mask, new Vector3(mat[3], mat[7], mat[11])));
                }
            });
            if (targets.Count > 1) targets.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));

            var matSlot = 0;
            var triggers = state.TriggersScratch;
            var liveTriggers = state.LiveTriggersScratch;
            triggers.Clear();
            liveTriggers.Clear();
            if (hasTriggers)
            {
                triggersQ.ForEachChunk((chunk, from, to) =>
                {
                    if (!chunk.TryGetColumn(VolumeComponents.TriggerVolume, out var tvCol) ||
                        !chunk.TryGetColumn(VolumeComponents.Volume, out var vCol) ||
                        !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                        !chunk.TryGetColumn(CoreComponents.Transform, out var tfCol))
                        return;
                    var tvWords = tvCol.Words; var tvFloats = tvCol.Floats; var tvStride = tvCol.StrideWords;
                    var vWords = vCol.Words; var vFloats = vCol.Floats; var vStride = vCol.StrideWords;
                    var gtFloats = gtCol.Floats; var gtStride = gtCol.StrideWords;
                    var tfWords = tfCol.Words; var tfFloats = tfCol.Floats; var tfStride = tfCol.StrideWords;
                    var entities = chunk.Entities;
                    for (var row = from; row < to; row++)
                    {
                        var e = entities[row];
                        var tb = row * tvStride;
                        var mat = state.RentMatrix(matSlot++);
                        ReadMatrixInto(gtFloats, row * gtStride, tfWords, tfFloats, row * tfStride, mat);
                        triggers.Add(new VolumeOverlapState.TriggerEntry(
                            e,
                            tvWords[tb + TrigFilterOff] ^ TrigFilterMask,
                            tvWords[tb + TrigFlagsOff],
                            tvFloats[tb + TrigCooldownOff],
                            ReadVolumeData(vWords, vFloats, row * vStride),
                            mat));
                        liveTriggers.Add(e);
                    }
                });
                if (triggers.Count > 1) triggers.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));
            }

            if (state.FiredOnce.Count > 0)
            {
                state.FiredOnce.RemoveWhere(e => !liveTriggers.Contains(e));
            }

            var nextActive = state.NextActive;
            var enters = state.EntersScratch;
            var stays = state.StaysScratch;
            var exits = state.ExitsScratch;
            nextActive.Clear();
            enters.Clear();
            stays.Clear();
            exits.Clear();

            for (var ti = 0; ti < triggers.Count; ti++)
            {
                var tr = triggers[ti];
                if (!tr.Vol.IsEnabled) continue;
                var once = (tr.Flags & (uint)TriggerVolumeFlags.Once) != 0u;
                for (var j = 0; j < targets.Count; j++)
                {
                    var (te, tMask, tPos) = targets[j];
                    if ((tMask & tr.FilterMask) == 0u) continue;
                    var inside = tr.Vol.IsUnbound || VolumeMath.EvaluateVolumeSdf(tPos, tr.Mat, tr.Vol) <= 0.0;
                    if (!inside) continue;
                    var key = (tr.Entity, te);
                    var msg = new VolumeOverlap(tr.Entity, te, tr.Vol.Channel);
                    if (state.Active.ContainsKey(key))
                    {
                        nextActive[key] = msg;
                        stays.Add(msg);
                        continue;
                    }
                    if (once && state.FiredOnce.Contains(tr.Entity)) continue;
                    if (tr.Cooldown > 0f && state.LastEnter.TryGetValue(key, out var prev) && state.Elapsed - prev < tr.Cooldown)
                        continue;
                    nextActive[key] = msg;
                    state.LastEnter[key] = state.Elapsed;
                    if (once) state.FiredOnce.Add(tr.Entity);
                    enters.Add(msg);
                }
            }

            foreach (var (k, prev) in state.Active)
            {
                if (!nextActive.ContainsKey(k)) exits.Add(prev);
            }
            if (exits.Count > 1)
            {
                exits.Sort(static (a, b) =>
                {
                    var cmp = a.Volume.Raw.CompareTo(b.Volume.Raw);
                    return cmp != 0 ? cmp : a.Target.Raw.CompareTo(b.Target.Raw);
                });
            }

            state.SwapActive();

            if (state.LastEnter.Count > 0)
            {
                var stale = state.StaleLastEnterScratch;
                stale.Clear();
                foreach (var k in state.LastEnter.Keys)
                {
                    if (!liveTriggers.Contains(k.Volume)) stale.Add(k);
                }
                for (var si = 0; si < stale.Count; si++) state.LastEnter.Remove(stale[si]);
            }

            if (enters.Count > 0)
            {
                var enteredWriter = ctx.MessagesWriter("entered");
                for (var i = 0; i < enters.Count; i++)
                {
                    var m = enters[i];
                    enteredWriter.Write(("volume", m.Volume), ("target", m.Target), ("channel", m.Channel));
                }
            }
            if (stays.Count > 0)
            {
                var stayedWriter = ctx.MessagesWriter("stayed");
                for (var i = 0; i < stays.Count; i++)
                {
                    var m = stays[i];
                    stayedWriter.Write(("volume", m.Volume), ("target", m.Target), ("channel", m.Channel));
                }
            }
            if (exits.Count > 0)
            {
                var exitedWriter = ctx.MessagesWriter("exited");
                for (var i = 0; i < exits.Count; i++)
                {
                    var m = exits[i];
                    exitedWriter.Write(("volume", m.Volume), ("target", m.Target), ("channel", m.Channel));
                }
            }

            if (!hasKills || targets.Count == 0) return;

            var kills = state.KillsScratch;
            kills.Clear();
            killsQ.ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VolumeComponents.KillVolume, out var kvCol) ||
                    !chunk.TryGetColumn(VolumeComponents.Volume, out var vCol) ||
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    return;
                var kvWords = kvCol.Words; var kvFloats = kvCol.Floats; var kvStride = kvCol.StrideWords;
                var vWords = vCol.Words; var vFloats = vCol.Floats; var vStride = vCol.StrideWords;
                var gtFloats = gtCol.Floats; var gtStride = gtCol.StrideWords;
                var tfWords = tfCol.Words; var tfFloats = tfCol.Floats; var tfStride = tfCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var kb = row * kvStride;
                    var mat = state.RentMatrix(matSlot++);
                    ReadMatrixInto(gtFloats, row * gtStride, tfWords, tfFloats, row * tfStride, mat);
                    kills.Add(new VolumeOverlapState.KillEntry(
                        entities[row],
                        kvWords[kb + KillFilterOff] ^ KillFilterMask,
                        kvFloats[kb + KillDpsOff],
                        ReadVolumeData(vWords, vFloats, row * vStride),
                        mat));
                }
            });
            if (kills.Count > 1) kills.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));

            var hazardWriter = ctx.MessagesWriter("hazard");
            for (var ki = 0; ki < kills.Count; ki++)
            {
                var k = kills[ki];
                if (!k.Vol.IsEnabled) continue;
                var lethal = k.Dps <= 0f ? 1u : 0u;
                var dmg = lethal == 1u ? 0f : k.Dps * dt;
                for (var j = 0; j < targets.Count; j++)
                {
                    var (te, tMask, tPos) = targets[j];
                    if ((tMask & k.FilterMask) == 0u) continue;
                    if (k.Vol.IsUnbound || VolumeMath.EvaluateVolumeSdf(tPos, k.Mat, k.Vol) <= 0.0)
                    {
                        hazardWriter.Write(("volume", k.Entity), ("target", te), ("damage", dmg), ("lethal", lethal));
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
