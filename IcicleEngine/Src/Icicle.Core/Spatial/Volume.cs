using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

[Flags]
public enum VolumeFlags : uint
{
    None = 0,
    /// <summary>Switches the Volume on.</summary>
    Enabled = 1,
    /// <summary>Lets the Volume reach everywhere instead of filling its shape.</summary>
    Unbound = 2,
}

[Flags]
public enum TriggerVolumeFlags : uint
{
    None = 0,
    /// <summary>Notices only the first entry of all, and no other after it.</summary>
    Once = 1,
}

public sealed record ActiveVolume(
    Entity Entity,
    Volume Volume,
    float[] Matrix,
    double Distance,
    double Weight);

/// <summary>One enabled Volume, where it is, and what a domain keeps on it.</summary>
public sealed record PlacedVolume<T>(Entity Entity, Volume Volume, float[] Matrix, T Data)
{
    public double WeightAt(Vector3 point) => VolumeMath.EvaluateVolumeWeight(point, Matrix, Volume);
}

/// <summary>Reads what a domain keeps on one row; <see langword="false"/> leaves the row out.</summary>
public delegate bool VolumeReader<T>(Chunk chunk, int row, out T data);

public readonly record struct VolumeOverlap(Entity Volume, Entity Target, uint Channel);

public enum VolumeShape
{
    Box,
    Sphere,
    /// <summary>A cylinder along Y with round ends beyond its height.</summary>
    Capsule,
}

/// <summary>A region of space around the Entity, in which the other Components on it that need one act, such as a <see cref="TriggerVolume"/> or fog.</summary>
[IcicleComponent("icicle.Volume", Icon = "collider", IconRank = 25, Requires = [typeof(Transform)], Track = true)]
public partial struct Volume
{
    /// <summary>The form of the region, with a capsule along Y. It turns and scales with the Transform.</summary>
    public VolumeShape Shape;

    /// <summary>Half the size of a box along each of its axes.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 HalfExtents = Vector3.One;

    /// <summary>Radius of a sphere or capsule.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float Radius = 1f;

    /// <summary>Half the height of the straight part of a capsule, without its round ends.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float HalfHeight = 1f;

    /// <summary>Where Volumes overlap, higher ones are applied later and so win over lower ones.</summary>
    public int Priority;

    /// <summary>How far outside the shape the effect fades out; 0 ends it at the surface. Triggers, blockers and streaming take the shape alone.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float BlendRadius;

    /// <summary>Strength of the effect inside, from 0 to 1, on settings, sound, fog and physics. Triggers, blockers and streaming do not look at it.</summary>
    [IcicleField(Slider = [0, 1])]
    public float Weight = 1f;

    /// <summary>Bits that a <see cref="StreamingSource"/> picks a <see cref="SubScene"/> by, and that the Messages of a <see cref="TriggerVolume"/> carry.</summary>
    public uint Channel = 1u;
    /// <summary><see cref="VolumeFlags.Enabled"/> switches the Volume on; <see cref="VolumeFlags.Unbound"/> lets it reach everywhere instead of filling its shape, which a <c>BlockingVolume</c> cannot.</summary>
    public VolumeFlags Flags = VolumeFlags.Enabled;

    public readonly bool IsEnabled => (Flags & VolumeFlags.Enabled) != 0;
    public readonly bool IsUnbound => (Flags & VolumeFlags.Unbound) != 0;
}

/// <summary>Lets a <see cref="TriggerVolume"/> and a <see cref="KillVolume"/> notice this Entity, by the position of its Transform.</summary>
[IcicleComponent("icicle.VolumeTarget", Icon = "pin", Requires = [typeof(Transform)])]
public partial struct VolumeTarget
{
    /// <summary>Bits of the groups it belongs to; a Volume notices it when its FilterMask shares one of them.</summary>
    public uint Mask = 0xFFFF_FFFFu;
}

/// <summary>Sends <see cref="VolumeEntered"/>, <see cref="VolumeStayed"/> and <see cref="VolumeExited"/> as each <see cref="VolumeTarget"/> comes, stays and goes. It needs no physics.</summary>
[IcicleComponent("icicle.TriggerVolume", Icon = "collider", IconRank = 40, Requires = [typeof(Volume)])]
public partial struct TriggerVolume
{
    /// <summary>Notices only an Entity whose <see cref="VolumeTarget.Mask"/> shares a bit with this.</summary>
    public uint FilterMask = 0xFFFF_FFFFu;
    /// <summary><see cref="TriggerVolumeFlags.Once"/> notices only the first entry of all, and no other after it.</summary>
    public TriggerVolumeFlags Flags;

    /// <summary>Time after an entry in which the same Entity does not count as entering again; if it is inside when the time is over, it enters then.</summary>
    [IcicleField(Min = 0, Unit = "s")]
    public float Cooldown;

    /// <summary>Whether a trigger that notices only the first entry has noticed it. The engine writes it, and a Scene keeps it; off again, the trigger waits for its first entry anew.</summary>
    public bool Fired;
}

/// <summary>What the <see cref="TriggerVolume"/>s know of this <see cref="VolumeTarget"/>, so that a saved game goes on as it was. The engine adds, writes and removes it.</summary>
[IcicleComponent("icicle.VolumeVisits", Icon = "collider")]
public partial struct VolumeVisits
{
    /// <summary>How many triggers one Entity can be inside, or wait for, without a saved game forgetting some of them.</summary>
    public const int Max = 8;

    /// <summary>The Entities with the triggers that it is inside of, or that do not notice it again yet; none in a place that is free.</summary>
    public InlineArray8<Entity> Triggers;

    /// <summary>For each of the triggers, the time until an entry counts again.</summary>
    [IcicleField(Unit = "s")]
    public InlineArray8<float> Waits;

    /// <summary>One bit for each of the triggers, set while it is inside.</summary>
    public uint Inside;
}

/// <summary>Sends <see cref="VolumeHazard"/> in every Step for each <see cref="VolumeTarget"/> inside. The Game decides what that does to it.</summary>
[IcicleComponent("icicle.KillVolume", Icon = "warning", IconRank = 40, Requires = [typeof(Volume)])]
public partial struct KillVolume
{
    /// <summary>Notices only an Entity whose <see cref="VolumeTarget.Mask"/> shares a bit with this.</summary>
    public uint FilterMask = 0xFFFF_FFFFu;

    /// <summary>Damage that an Entity takes per second inside; 0 reports it as lethal instead.</summary>
    [IcicleField(Min = 0)]
    public float DamagePerSecond;
}

/// <summary>Composable spatial volume components (<c>box</c>, <c>sphere</c>, Y-axis <c>capsule</c>).</summary>
public static class VolumeComponents
{
    public static IReadOnlyList<string> Shapes { get; } = ["box", "sphere", "capsule"];

    public static ComponentDefinition<Volume> Volume => global::Icicle.Core.Volume.Definition;

    public static ComponentDefinition<VolumeTarget> VolumeTarget => global::Icicle.Core.VolumeTarget.Definition;

    public static ComponentDefinition<TriggerVolume> TriggerVolume => global::Icicle.Core.TriggerVolume.Definition;

    public static ComponentDefinition<KillVolume> KillVolume => global::Icicle.Core.KillVolume.Definition;

    public static ComponentDefinition<VolumeVisits> VolumeVisits => global::Icicle.Core.VolumeVisits.Definition;
}

/// <summary>Sent in the Step in which a <see cref="VolumeTarget"/> comes into a <see cref="TriggerVolume"/>.</summary>
[IcicleMessage("icicle.VolumeEntered")]
public partial struct VolumeEntered
{
    /// <summary>The Entity with the <see cref="TriggerVolume"/>.</summary>
    public Entity Volume;
    /// <summary>The Entity that came in.</summary>
    public Entity Target;
    /// <summary>The Channel of the Volume, to tell triggers apart.</summary>
    public uint Channel;
}

/// <summary>Sent in every Step after the first in which a <see cref="VolumeTarget"/> is still inside a <see cref="TriggerVolume"/>.</summary>
[IcicleMessage("icicle.VolumeStayed")]
public partial struct VolumeStayed
{
    /// <summary>The Entity with the <see cref="TriggerVolume"/>.</summary>
    public Entity Volume;
    /// <summary>The Entity that is inside.</summary>
    public Entity Target;
    /// <summary>The Channel of the Volume, to tell triggers apart.</summary>
    public uint Channel;
}

/// <summary>Sent when a <see cref="VolumeTarget"/> leaves a <see cref="TriggerVolume"/>, or when either of them is switched off or gone.</summary>
[IcicleMessage("icicle.VolumeExited")]
public partial struct VolumeExited
{
    /// <summary>The Entity with the <see cref="TriggerVolume"/>; it may no longer exist.</summary>
    public Entity Volume;
    /// <summary>The Entity that left; it may no longer exist.</summary>
    public Entity Target;
    /// <summary>The Channel that the Volume had while the Entity was inside, to tell triggers apart.</summary>
    public uint Channel;
}

/// <summary>Sent in every Step for each <see cref="VolumeTarget"/> inside a <see cref="KillVolume"/>.</summary>
[IcicleMessage("icicle.VolumeHazard")]
public partial struct VolumeHazard
{
    /// <summary>The Entity with the <see cref="KillVolume"/>.</summary>
    public Entity Volume;
    /// <summary>The Entity that is inside.</summary>
    public Entity Target;
    /// <summary>Damage for this Step alone; 0 when lethal.</summary>
    public float Damage;
    /// <summary>1 when the Volume kills at once, because its <see cref="KillVolume.DamagePerSecond"/> is 0; otherwise 0.</summary>
    public uint Lethal;
}

/// <summary>Deterministic overlap and hazard messages emitted by <see cref="VolumePlugin"/>.</summary>
public static class VolumeMessages
{
    public static MessageDefinition<VolumeEntered> Entered => VolumeEntered.Definition;
    public static MessageDefinition<VolumeStayed> Stayed => VolumeStayed.Definition;
    public static MessageDefinition<VolumeExited> Exited => VolumeExited.Definition;
    public static MessageDefinition<VolumeHazard> Hazard => VolumeHazard.Definition;
}

/// <summary>Transient overlap tracking state held by <see cref="VolumePlugin"/>.</summary>
public sealed class VolumeOverlapState : IGoesBack
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<VolumeOverlapState>("icicle.VolumeOverlapState", state: false);

    internal readonly record struct TriggerEntry(Entity Entity, TriggerVolume Trigger, Volume Vol, float[] Mat);
    internal readonly record struct KillEntry(Entity Entity, uint FilterMask, float Dps, Volume Vol, float[] Mat);

    public double Elapsed { get; set; }
    public Dictionary<(Entity Volume, Entity Target), VolumeOverlap> Active { get; private set; } = [];
    /// <summary>When an entry counts again, for each Entity that a trigger with a cooldown waits for.</summary>
    public Dictionary<(Entity Volume, Entity Target), double> WaitsUntil { get; } = [];

    internal Dictionary<(Entity Volume, Entity Target), VolumeOverlap> NextActive = [];
    internal readonly List<(Entity Entity, uint Mask, Vector3 Pos)> TargetsScratch = [];
    internal readonly List<TriggerEntry> TriggersScratch = [];
    internal readonly List<KillEntry> KillsScratch = [];
    internal readonly Dictionary<Entity, uint> LiveTriggersScratch = [];
    internal readonly Dictionary<Entity, (VolumeVisits Before, VolumeVisits Now)> VisitsScratch = [];
    internal bool ToldOfTooMany;
    internal readonly List<VolumeOverlap> EntersScratch = [];
    internal readonly List<VolumeOverlap> StaysScratch = [];
    internal readonly List<VolumeOverlap> ExitsScratch = [];
    internal readonly List<float[]> MatrixPool = [];

    private sealed record Image(
        double Elapsed, KeyValuePair<(Entity Volume, Entity Target), VolumeOverlap>[] Active, KeyValuePair<(Entity Volume, Entity Target), double>[] WaitsUntil);

    object IGoesBack.Capture() => new Image(Elapsed, [.. Active], [.. WaitsUntil]);

    void IGoesBack.GoBack(object image)
    {
        var was = (Image)image;
        Elapsed = was.Elapsed;
        Active.Clear();
        foreach (var (key, overlap) in was.Active) Active.Add(key, overlap);
        WaitsUntil.Clear();
        foreach (var (key, until) in was.WaitsUntil) WaitsUntil.Add(key, until);
    }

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

    private static double Hypot3(double x, double y, double z) =>
        Math.Sqrt(x * x + y * y + z * z);

    /// <summary>
    /// World-meter signed distance from <paramref name="point"/> to <paramref name="volume"/> placed by
    /// row-major 3x4 <paramref name="matrix"/> (supports rotation and non-uniform scale).
    /// Negative inside, 0 on boundary, positive outside, <c>+Infinity</c> on degenerate scale.
    /// </summary>
    public static double EvaluateVolumeSdf(Vector3 point, ReadOnlySpan<float> matrix, in Volume volume)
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

        if (volume.Shape == VolumeShape.Box)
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

        if (volume.Shape == VolumeShape.Sphere)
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

    public static double SignedDistanceToVolume(Vector3 point, ReadOnlySpan<float> matrix, in Volume volume) =>
        EvaluateVolumeSdf(point, matrix, volume);

    /// <summary>Evaluates cubic smoothstep blend weight in <c>[0, 1]</c> across <c>(0, blendRadius)</c>.</summary>
    public static double EvaluateVolumeWeight(Vector3 point, ReadOnlySpan<float> matrix, in Volume volume)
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
    public static float[] VolumeWorldAabb(ReadOnlySpan<float> matrix, in Volume volume)
    {
        var tx = matrix[3];
        var ty = matrix[7];
        var tz = matrix[11];
        var hx = volume.Shape == VolumeShape.Box ? MathF.Max(0f, volume.HalfExtents.X) : MathF.Max(0f, volume.Radius);
        var hy = volume.Shape == VolumeShape.Box
            ? MathF.Max(0f, volume.HalfExtents.Y)
            : volume.Shape == VolumeShape.Sphere
                ? MathF.Max(0f, volume.Radius)
                : MathF.Max(0f, volume.HalfHeight) + MathF.Max(0f, volume.Radius);
        var hz = volume.Shape == VolumeShape.Box ? MathF.Max(0f, volume.HalfExtents.Z) : MathF.Max(0f, volume.Radius);

        var ex = MathF.Abs(matrix[0]) * hx + MathF.Abs(matrix[1]) * hy + MathF.Abs(matrix[2]) * hz;
        var ey = MathF.Abs(matrix[4]) * hx + MathF.Abs(matrix[5]) * hy + MathF.Abs(matrix[6]) * hz;
        var ez = MathF.Abs(matrix[8]) * hx + MathF.Abs(matrix[9]) * hy + MathF.Abs(matrix[10]) * hz;
        return [tx - ex, ty - ey, tz - ez, tx + ex, ty + ey, tz + ez];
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

    /// <summary>
    /// The enabled Volumes among the rows of <paramref name="query"/> in blend order: ascending priority, then Entity.
    /// <paramref name="read"/> takes what a domain keeps on the row, or leaves the row out.
    /// </summary>
    /// <param name="now">
    /// Places each Volume by the Transforms as they are now: for a question asked between Steps, and for the simulation, which must
    /// not see the interpolated pose of a Rigid Body. Otherwise a Volume is where its GlobalTransform says.
    /// </param>
    public static List<PlacedVolume<T>> Collect<T>(Query query, VolumeReader<T> read, bool now = false)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(read);
        var volumes = new List<PlacedVolume<T>>();
        query.ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(VolumeComponents.Volume, out var volumeCol)) return;
            var hasGlobal = chunk.TryGetColumn(CoreComponents.GlobalTransform, out var globalCol);
            var entities = chunk.Entities;
            for (var row = from; row < to; row++)
            {
                var volume = volumeCol.Get<Volume>(row);
                if (!volume.IsEnabled || !read(chunk, row, out var data)) continue;
                ReadOnlySpan<float> propagated = hasGlobal && !now ? globalCol.Floats.Slice(row * globalCol.StrideWords, 12) : default;
                var matrix = TransformMath.CurrentGlobalMatrix(query.World, entities[row], propagated).ToArray();
                volumes.Add(new PlacedVolume<T>(entities[row], volume, matrix, data));
            }
        });
        volumes.Sort(static (a, b) =>
        {
            var byPriority = a.Volume.Priority.CompareTo(b.Volume.Priority);
            return byPriority != 0 ? byPriority : a.Entity.Raw.CompareTo(b.Entity.Raw);
        });
        return volumes;
    }

    /// <summary>
    /// Blends what <paramref name="volumes"/> hold over <paramref name="state"/>, one after the other, each by its weight at
    /// <paramref name="point"/>. Without a point only the Volumes without limits count.
    /// </summary>
    public static TState Blend<T, TState>(
        List<PlacedVolume<T>> volumes,
        Vector3? point,
        TState state,
        Func<TState, T, double, TState> over)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(over);
        foreach (var volume in volumes)
        {
            if (point is null && !volume.Volume.IsUnbound) continue;
            var weight = volume.WeightAt(point ?? Vector3.Zero);
            if (weight > 0.0) state = over(state, volume.Data, weight);
        }
        return state;
    }

    /// <summary>
    /// Blends one row of a Component over another, into <paramref name="blended"/>. Floats, alone, in a vector or in an array, move
    /// by <paramref name="weight"/>; every other field is that of <paramref name="under"/> below half the weight and that of
    /// <paramref name="over"/> from there on.
    /// </summary>
    public static void BlendRow(ComponentSchema schema, ReadOnlySpan<uint> under, ReadOnlySpan<uint> over, float weight, Span<uint> blended)
    {
        ArgumentNullException.ThrowIfNull(schema);
        (weight < 0.5f ? under : over)[..schema.StrideWords].CopyTo(blended);
        foreach (var (_, field, _, at) in schema.Fields)
        {
            var leaf = field;
            while (leaf.Element is { } element) leaf = element;
            if (leaf.Kind != FieldKind.F32) continue;
            for (var word = at; word < at + field.WordCount; word++)
            {
                var mask = schema.FullMask?[word] ?? 0u;
                var from = BitConverter.UInt32BitsToSingle(under[word] ^ mask);
                var to = BitConverter.UInt32BitsToSingle(over[word] ^ mask);
                blended[word] = FieldSchema.FloatToCanonicalBits(from + (to - from) * weight) ^ mask;
            }
        }
    }

    private static readonly QuerySpec AllVolumes = new([QueryTerm.Read(VolumeComponents.Volume)]);

    /// <summary>Collects all enabled volumes with <c>weight &gt; 0</c> at <paramref name="point"/>, sorted by <c>(priority asc, entity asc)</c>.</summary>
    public static IReadOnlyList<ActiveVolume> CollectActiveVolumes(
        World world,
        Vector3 point,
        uint? channelMask = null,
        bool includeUnbound = true)
    {
        ArgumentNullException.ThrowIfNull(world);
        var active = new List<ActiveVolume>();
        foreach (var (entity, volume, matrix, _) in Collect<bool>(world.Query(AllVolumes), static (_, _, out any) => any = true, now: true))
        {
            if (volume.IsUnbound && !includeUnbound) continue;
            if (channelMask.HasValue && (volume.Channel & channelMask.Value) == 0u) continue;
            var weight = EvaluateVolumeWeight(point, matrix, volume);
            if (weight <= 0.0) continue;
            var distance = volume.IsUnbound ? double.NegativeInfinity : EvaluateVolumeSdf(point, matrix, volume);
            active.Add(new ActiveVolume(entity, volume, matrix, distance, weight));
        }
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

    private static readonly ColumnField<uint> TargetMask = VolumeComponents.VolumeTarget.Schema.Column<uint>("mask");
    private static readonly ColumnField<uint> KillFilterMask = VolumeComponents.KillVolume.Schema.Column<uint>("filterMask");
    private static readonly ColumnField<float> KillDps = VolumeComponents.KillVolume.Schema.Column<float>("damagePerSecond");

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
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["targets"] = SystemParam.Query([QueryTerm.Read(VolumeComponents.VolumeTarget), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Read(CoreComponents.Transform)]),
            ["triggers"] = SystemParam.Query([QueryTerm.Read(VolumeComponents.TriggerVolume), QueryTerm.Read(VolumeComponents.Volume), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Read(CoreComponents.Transform)]),
            ["visits"] = SystemParam.Query([QueryTerm.Read(VolumeComponents.VolumeVisits)]),
            ["log"] = SystemParam.Log(),
            ["commands"] = SystemParam.Commands(),
            ["kills"] = SystemParam.Query([QueryTerm.Read(VolumeComponents.KillVolume), QueryTerm.Read(VolumeComponents.Volume), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Read(CoreComponents.Transform)]),
            ["entered"] = SystemParam.WriteMessages(VolumeMessages.Entered),
            ["stayed"] = SystemParam.WriteMessages(VolumeMessages.Stayed),
            ["exited"] = SystemParam.WriteMessages(VolumeMessages.Exited),
            ["hazard"] = SystemParam.WriteMessages(VolumeMessages.Hazard),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<VolumeOverlapState>("state");
            var dt = ctx.Resource<TimeData>("time").Dt;
            state.Elapsed += dt;

            var triggersQ = ctx.Query("triggers");
            var killsQ = ctx.Query("kills");
            var hasTriggers = triggersQ.Any();
            var hasKills = killsQ.Any();
            var visits = state.VisitsScratch;
            visits.Clear();
            ctx.Query("visits").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VolumeComponents.VolumeVisits, out var column)) return;
                for (var row = from; row < to; row++) visits.Add(chunk.Entities[row], (column.Get<VolumeVisits>(row), default));
            });
            if (!hasTriggers && !hasKills && visits.Count == 0 && state.Active.Count == 0 && state.WaitsUntil.Count == 0) return;

            var targets = state.TargetsScratch;
            targets.Clear();
            ctx.Query("targets").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(VolumeComponents.VolumeTarget, out var vtCol) ||
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol))
                    return;
                var gtFloats = gtCol.Floats; var gtStride = gtCol.StrideWords;
                var entities = chunk.Entities;
                Span<float> mat = stackalloc float[12];
                for (var row = from; row < to; row++)
                {
                    TransformMath.CurrentGlobalMatrix(ctx.Hierarchy, entities[row], gtFloats.Slice(row * gtStride, 12)).CopyTo(mat);
                    targets.Add((entities[row], vtCol.Get(TargetMask, row), new Vector3(mat[3], mat[7], mat[11])));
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
                        !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol))
                        return;
                    var gtFloats = gtCol.Floats; var gtStride = gtCol.StrideWords;
                    var entities = chunk.Entities;
                    for (var row = from; row < to; row++)
                    {
                        var e = entities[row];
                        var mat = state.RentMatrix(matSlot++);
                        TransformMath.CurrentGlobalMatrix(ctx.Hierarchy, entities[row], gtFloats.Slice(row * gtStride, 12)).CopyTo(mat);
                        triggers.Add(new VolumeOverlapState.TriggerEntry(
                            e,
                            tvCol.Get<TriggerVolume>(row),
                            vCol.Get<Volume>(row),
                            mat));
                        liveTriggers.Add(e, triggers[^1].Vol.Channel);
                    }
                });
                if (triggers.Count > 1) triggers.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));
            }

            // What only the Component knows comes from a Scene that was loaded.
            foreach (var (target, (known, _)) in visits)
            {
                for (var i = 0; i < VolumeVisits.Max; i++)
                {
                    var key = (Volume: known.Triggers[i], Target: target);
                    if (!liveTriggers.TryGetValue(key.Volume, out var channel) || state.Active.ContainsKey(key) || state.WaitsUntil.ContainsKey(key)) continue;
                    if ((known.Inside & 1u << i) != 0u) state.Active.Add(key, new VolumeOverlap(key.Volume, target, channel));
                    if (known.Waits[i] > 0f) state.WaitsUntil.Add(key, state.Elapsed - dt + known.Waits[i]);
                }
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
                var once = (tr.Trigger.Flags & TriggerVolumeFlags.Once) != 0;
                var fired = tr.Trigger.Fired;
                for (var j = 0; j < targets.Count; j++)
                {
                    var (te, tMask, tPos) = targets[j];
                    if ((tMask & tr.Trigger.FilterMask) == 0u) continue;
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
                    if (once && fired) continue;
                    if (state.WaitsUntil.TryGetValue(key, out var until) && state.Elapsed < until) continue;
                    nextActive[key] = msg;
                    if (tr.Trigger.Cooldown > 0f) state.WaitsUntil[key] = state.Elapsed + tr.Trigger.Cooldown;
                    fired = true;
                    enters.Add(msg);
                }
                if (once && fired && !tr.Trigger.Fired) ctx.Commands.Insert(tr.Entity, VolumeComponents.TriggerVolume.Init(("fired", true)));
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

            foreach (var (key, until) in state.WaitsUntil)
            {
                // Removing while going through is safe.
                if (until <= state.Elapsed || !liveTriggers.ContainsKey(key.Volume)) state.WaitsUntil.Remove(key);
            }
            Keep(ctx, state);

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
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol))
                    return;
                var gtFloats = gtCol.Floats; var gtStride = gtCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var mat = state.RentMatrix(matSlot++);
                    TransformMath.CurrentGlobalMatrix(ctx.Hierarchy, entities[row], gtFloats.Slice(row * gtStride, 12)).CopyTo(mat);
                    kills.Add(new VolumeOverlapState.KillEntry(
                        entities[row],
                        kvCol.Get(KillFilterMask, row),
                        kvCol.Get(KillDps, row),
                        vCol.Get<Volume>(row),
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

    /// <summary>Brings the <see cref="VolumeVisits"/> of every target up to date. A trigger keeps its place there, so that a loaded game has the same.</summary>
    private static void Keep(SystemContext ctx, VolumeOverlapState state)
    {
        var visits = state.VisitsScratch;
        foreach (var target in visits.Keys)
        {
            ref var kept = ref CollectionsMarshal.GetValueRefOrNullRef(visits, target);
            kept.Now = kept.Before;
            kept.Now.Inside = 0u;
            for (var i = 0; i < VolumeVisits.Max; i++) Put(ref kept.Now, i, kept.Now.Triggers[i], target);
        }
        foreach (var entered in state.EntersScratch)
        {
            ref var kept = ref CollectionsMarshal.GetValueRefOrAddDefault(visits, entered.Target, out var had);
            if (!had) kept = (new VolumeVisits(), new VolumeVisits());
            ReadOnlySpan<Entity> places = kept.Now.Triggers;
            if (places.Contains(entered.Volume)) continue;
            if (places.IndexOf(Entity.None) is >= 0 and var free)
            {
                Put(ref kept.Now, free, entered.Volume, entered.Target);
            }
            else if (!state.ToldOfTooMany)
            {
                state.ToldOfTooMany = true;
                ctx.Logger.Warn($"Entity {entered.Target} is in more than {VolumeVisits.Max} triggers at once. A saved game remembers {VolumeVisits.Max} of them and enters the others again.");
            }
        }
        foreach (var (target, (before, now)) in visits)
        {
            if (!((ReadOnlySpan<Entity>)now.Triggers).ContainsAnyExcept(Entity.None)) ctx.Commands.Remove<VolumeVisits>(target);
            else if (now.Inside != before.Inside || !((ReadOnlySpan<Entity>)now.Triggers).SequenceEqual(before.Triggers) || !((ReadOnlySpan<float>)now.Waits).SequenceEqual(before.Waits)) ctx.Commands.Set(target, now);
        }

        void Put(ref VolumeVisits known, int place, Entity trigger, Entity target)
        {
            var inside = state.Active.ContainsKey((trigger, target));
            var waits = state.WaitsUntil.TryGetValue((trigger, target), out var until);
            known.Triggers[place] = inside || waits ? trigger : Entity.None;
            known.Waits[place] = waits ? (float)(until - state.Elapsed) : 0f;
            if (inside) known.Inside |= 1u << place;
        }
    }

    private static string[] DomainKindsOf(World world, Entity e)
    {
        if (!world.TryLocate(e, out var arch, out _, out _)) return [];
        return arch.Components
            .Select(static c => c.Id)
            .Where(static id => !BaseComponentIds.Contains(id))
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();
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
                var v = ctx.App.World.Get<Volume>(e);
                arr.Add((JsonNode?)new JsonObject
                {
                    ["entity"] = ValueCodec.EncodeEntityId(e),
                    ["shape"] = VolumeComponents.Shapes[(int)v.Shape],
                    ["halfExtents"] = FloatArray([v.HalfExtents.X, v.HalfExtents.Y, v.HalfExtents.Z]),
                    ["radius"] = (double)v.Radius,
                    ["halfHeight"] = (double)v.HalfHeight,
                    ["priority"] = v.Priority,
                    ["blendRadius"] = (double)v.BlendRadius,
                    ["weight"] = (double)v.Weight,
                    ["channel"] = v.Channel,
                    ["enabled"] = v.IsEnabled,
                    ["unbound"] = v.IsUnbound,
                    ["matrix"] = FloatArray(TransformMath.CurrentGlobalMatrix(ctx.App.World, e)),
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
                ["channelMask"] = new() { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = uint.MaxValue },
                ["includeUnbound"] = JsonSchemaValidator.BoolSchema().WithDefault(true),
            },
            required: ["point"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var active = VolumeMath.CollectActiveVolumes(ctx.App.World, new Vector3(p.Floats("point", 3)), (uint?)p.LongOrNull("channelMask"), p.Bool("includeUnbound"));
            var arr = new JsonArray();
            foreach (var a in active)
            {
                arr.Add((JsonNode?)new JsonObject
                {
                    ["entity"] = ValueCodec.EncodeEntityId(a.Entity),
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
            ["volume"] = ValueCodec.EntityRefSchema,
            ["target"] = ValueCodec.EntityRefSchema,
        }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var fVol = p.EntityOrNull(ctx.App.World, "volume");
            var fTgt = p.EntityOrNull(ctx.App.World, "target");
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
                    ["volume"] = ValueCodec.EncodeEntityId(ov.Volume),
                    ["target"] = ValueCodec.EncodeEntityId(ov.Target),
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
                ["entity"] = ValueCodec.EntityRefSchema,
                ["point"] = Vec3Schema,
            },
            required: ["entity", "point"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var e = p.Entity(ctx.App.World, "entity");
            if (!ctx.App.World.TryGet<Volume>(e, out var vol))
                throw IcicleError.InvalidParams("entity", "Entity does not have an icicle.Volume Component");
            var pt = new Vector3(p.Floats("point", 3));
            var mat = TransformMath.CurrentGlobalMatrix(ctx.App.World, e);
            var dist = vol.IsUnbound ? double.NegativeInfinity : VolumeMath.EvaluateVolumeSdf(pt, mat, vol);
            return new JsonObject
            {
                ["entity"] = ValueCodec.EncodeEntityId(e),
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
            VolumeComponents.VolumeVisits,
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
