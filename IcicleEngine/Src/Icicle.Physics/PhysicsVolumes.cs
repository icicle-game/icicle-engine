using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Domain volume systems (<c>PhysicsVolume</c>, <c>BlockingVolume</c>) and NavMesh volume triangle clipping.</summary>
public static class PhysicsVolumes
{
    public const string ApplySystemId = "icicle.physics.volumes";
    public const string BlockingSystemId = "icicle.physics.blocking_volumes";

    private static bool ReadPhysicsVolume(Chunk chunk, int row, out PhysicsVolume data)
    {
        chunk.TryGetColumn(PhysicsComponents.PhysicsVolume, out var column);
        data = column.Get<PhysicsVolume>(row);
        return true;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    /// <summary>What moves a body at a place: what it goes by itself, changed by each Volume it is in, in ascending <c>(priority, entity)</c> order.</summary>
    internal static BodyDynamicProperties Over(List<PlacedVolume<PhysicsVolume>> volumes, Vector3 place, in BodyDynamicProperties own, uint layers, Vector3 gravity)
    {
        var pull = gravity * own.GravityScale;
        var extraAccel = Vector3.Zero;
        var linDrag = 0f;
        var angDrag = 0f;
        var touched = false;

        foreach (var volume in volumes)
        {
            var av = volume.Data;
            if ((layers & av.FilterMask) == 0u) continue;
            var w = (float)volume.WeightAt(place);
            if (w <= 0f) continue;
            touched = true;
            var targetGrav = (av.Flags & PhysicsVolumeFlags.OverrideGravity) != 0
                ? av.Gravity
                : gravity * (av.GravityScale * own.GravityScale);
            pull = SimMath.Lerp(pull, targetGrav, w);
            if ((av.Flags & PhysicsVolumeFlags.Fluid) != 0 && av.Buoyancy > 0f)
            {
                extraAccel -= gravity * (av.Buoyancy * w);
            }
            extraAccel += av.Acceleration * w;
            linDrag = Lerp(linDrag, av.LinearDrag, w);
            angDrag = Lerp(angDrag, av.AngularDrag, w);
        }

        return !touched ? own : new BodyDynamicProperties(
            GravityScale: own.GravityScale,
            LinearDamping: MathF.Max(0f, own.LinearDamping + linDrag),
            AngularDamping: MathF.Max(0f, own.AngularDamping + angDrag),
            OverrideGravity: true,
            CustomGravity: pull,
            ExtraAcceleration: extraAccel);
    }

    private static void EvaluateCharacters(PhysicsSyncState sync, Chunk chunk, int from, int to, ComponentDefinition ccDef, bool planar)
    {
        if (!chunk.TryGetColumn(ccDef, out var ccCol) || !chunk.TryGetColumn(CoreComponents.Transform, out var tfCol)) return;
        var entities = chunk.Entities;
        for (var row = from; row < to; row++)
        {
            var layers = ccCol.Get(PhysicsStep.CcLayers, row);
            var pos = tfCol.Get(PhysicsStep.TfTranslation, row);
            if (planar) pos.Z = 0f;

            var accel = Vector3.Zero;
            var linDrag = 0f;
            var touched = false;
            foreach (var volume in sync.Volumes)
            {
                var av = volume.Data;
                if ((av.Flags & PhysicsVolumeFlags.AffectCharacters) == 0) continue;
                if ((layers & av.FilterMask) == 0u) continue;
                var w = (float)volume.WeightAt(pos);
                if (w <= 0f) continue;
                touched = true;
                if ((av.Flags & PhysicsVolumeFlags.Fluid) != 0 && av.Buoyancy > 0f)
                {
                    accel -= sync.Gravity * (av.Buoyancy * w);
                }
                accel += av.Acceleration * w;
                linDrag = Lerp(linDrag, av.LinearDrag, w);
            }

            if (touched) sync.CharacterForces[entities[row]] = (accel, linDrag);
        }
    }

    /// <summary>
    /// Begins the physics step: finds the active <c>PhysicsVolume</c> regions in ascending <c>(priority, entity)</c> order, which
    /// <see cref="PhysicsStep.PrepareSystem"/> then applies to each body in place (zero body fingerprint rebuilds), and pushes
    /// the characters in them by an acceleration and a drag that the backend integrates without touching <c>CharacterMove</c>.
    /// </summary>
    public static SystemDefinition ApplyPhysicsVolumesSystem { get; } = SystemDefinition.Define(
        ApplySystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsVolumeSetId],
        edit: EditPolicy.Skip,
        local: false,
        paramsMap: new()
        {
            ["state"] = SystemParam.ResMut(PhysicsResources.SyncState),
            ["gravity"] = SystemParam.Res(PhysicsResources.Gravity),
            ["console"] = SystemParam.Res(ConsoleValues.Resource),
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["volumes"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.PhysicsVolume),
                QueryTerm.Read(VolumeComponents.Volume),
                QueryTerm.Read(CoreComponents.Transform),
            ]),
            ["characters"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.CharacterController),
                QueryTerm.Read(CoreComponents.Transform),
            ]),
            ["characters2d"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.CharacterController2D),
                QueryTerm.Read(CoreComponents.Transform),
            ]),
        },
        run: static ctx =>
        {
            var sync = ctx.Resource<PhysicsSyncState>("state");
            sync.BeginStep(PhysicsStep.GravityOf(ctx));
            var volQuery = ctx.Query("volumes");
            if (!volQuery.Any()) return;

            sync.Volumes = VolumeMath.Collect<PhysicsVolume>(volQuery, ReadPhysicsVolume, now: true);
            if (sync.Volumes.Count == 0) return;

            ctx.Query("characters").ForEachChunk((chunk, from, to) =>
                EvaluateCharacters(sync, chunk, from, to, PhysicsComponents.CharacterController, false));
            ctx.Query("characters2d").ForEachChunk((chunk, from, to) =>
                EvaluateCharacters(sync, chunk, from, to, PhysicsComponents.CharacterController2D, true));
        });

    /// <summary>Keeps each <c>BlockingVolume</c>'s static <c>RigidBody</c> and <c>Collider</c> synchronized with its <c>Volume</c>.</summary>
    public static SystemDefinition SyncBlockingVolumesSystem { get; } = SystemDefinition.Define(
        BlockingSystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        before: [PhysicsStep.PrepareSystemId],
        paramsMap: new()
        {
            ["blockers"] = SystemParam.Query(
                [
                    QueryTerm.Read(VolumeComponents.Volume),
                    QueryTerm.Write(PhysicsComponents.RigidBody),
                    QueryTerm.Write(PhysicsComponents.Collider),
                ],
                new QueryFilter(With: [PhysicsComponents.BlockingVolume], Changed: [VolumeComponents.Volume])),
        },
        run: static ctx => ctx.Query("blockers").ForEach((_, r) =>
        {
            var vol = r.Get(VolumeComponents.Volume);
            var body = r.Get(PhysicsComponents.RigidBody);
            if (body.Kind != RigidBodyKind.Static) r.Set(PhysicsComponents.RigidBody, body with { Kind = RigidBodyKind.Static });

            var shape = BodyRows.ShapeOf(vol.Shape);
            var was = r.Get(PhysicsComponents.Collider);
            if (was.Shape != shape || was.HalfExtents != vol.HalfExtents || was.Radius != vol.Radius || was.HalfHeight != vol.HalfHeight)
                r.Set(PhysicsComponents.Collider, was with { Shape = shape, HalfExtents = vol.HalfExtents, Radius = vol.Radius, HalfHeight = vol.HalfHeight });
        }));

    private static List<Vector3> ClipPolygonPlane(List<Vector3> poly, Vector3 normal, float d)
    {
        if (poly.Count == 0) return poly;
        var output = new List<Vector3>(poly.Count + 1);
        var prev = poly[^1];
        var prevDist = Vector3.Dot(prev, normal) - d;
        foreach (var curr in poly)
        {
            var currDist = Vector3.Dot(curr, normal) - d;
            var prevIn = prevDist <= 1e-5f;
            var currIn = currDist <= 1e-5f;
            if (prevIn != currIn)
            {
                var denom = prevDist - currDist;
                var t = MathF.Abs(denom) > 1e-9f ? prevDist / denom : 0f;
                output.Add(prev + (curr - prev) * t);
            }
            if (currIn) output.Add(curr);
            prev = curr;
            prevDist = currDist;
        }
        return output;
    }

    private static List<Vector3> ClipTriangleToBoxVolume(
        Vector3 a,
        Vector3 b,
        Vector3 c,
        ReadOnlySpan<float> m,
        Vector3 halfExtents)
    {
        var center = new Vector3(m[3], m[7], m[11]);
        var ax = new Vector3(m[0], m[4], m[8]);
        var ay = new Vector3(m[1], m[5], m[9]);
        var az = new Vector3(m[2], m[6], m[10]);
        var sx = ax.Length();
        var sy = ay.Length();
        var sz = az.Length();
        if (sx <= 1e-8f || sy <= 1e-8f || sz <= 1e-8f) return [];

        ReadOnlySpan<(Vector3 Axis, float Half)> axes =
        [
            (ax / sx, MathF.Max(0f, halfExtents.X) * sx),
            (ay / sy, MathF.Max(0f, halfExtents.Y) * sy),
            (az / sz, MathF.Max(0f, halfExtents.Z) * sz),
        ];

        var poly = new List<Vector3>(8) { a, b, c };
        foreach (var (axis, h) in axes)
        {
            var cDot = Vector3.Dot(center, axis);
            poly = ClipPolygonPlane(poly, axis, cDot + h);
            if (poly.Count < 3) return [];
            poly = ClipPolygonPlane(poly, -axis, -cDot + h);
            if (poly.Count < 3) return [];
        }
        return poly;
    }

    private static readonly QuerySpec NavBounds = new([QueryTerm.Read(VolumeComponents.Volume)], new QueryFilter(With: [PhysicsComponents.NavBoundsVolume]));
    private static readonly QuerySpec NavModifiers = new([QueryTerm.Read(VolumeComponents.Volume), QueryTerm.Read(PhysicsComponents.NavModifierVolume)]);

    private static bool ReadExcludes(Chunk chunk, int row, out bool excludes)
    {
        chunk.TryGetColumn(PhysicsComponents.NavModifierVolume, out var column);
        excludes = column.Get<NavModifierVolume>(row).Mode == NavModifierMode.Exclude;
        return true;
    }

    /// <summary>Clips and filters world-space triangle floats against enabled <c>NavBoundsVolume</c> and <c>NavModifierVolume</c> entities.</summary>
    public static float[] FilterNavTrianglesByVolumes(World world, ReadOnlySpan<float> raw)
    {
        ArgumentNullException.ThrowIfNull(world);
        var bounds = VolumeMath.Collect<bool>(world.Query(NavBounds), static (_, _, out any) => any = true, now: true);
        var modifiers = VolumeMath.Collect<bool>(world.Query(NavModifiers), ReadExcludes, now: true);
        if (bounds.Count == 0 && modifiers.Count == 0) return raw.ToArray();

        List<float> bounded;
        if (bounds.Count == 0 || bounds.Any(static b => b.Volume.IsUnbound))
        {
            bounded = new List<float>(raw.Length);
            for (var i = 0; i < raw.Length; i++) bounded.Add(raw[i]);
        }
        else
        {
            bounded = new List<float>(raw.Length);
            for (var i = 0; i + 8 < raw.Length; i += 9)
            {
                var a = new Vector3(raw[i], raw[i + 1], raw[i + 2]);
                var b = new Vector3(raw[i + 3], raw[i + 4], raw[i + 5]);
                var c = new Vector3(raw[i + 6], raw[i + 7], raw[i + 8]);
                foreach (var (_, vol, mat, _) in bounds)
                {
                    if (vol.Shape == VolumeShape.Box)
                    {
                        var poly = ClipTriangleToBoxVolume(a, b, c, mat, vol.HalfExtents);
                        for (var k = 1; k + 1 < poly.Count; k++)
                        {
                            PushTri(bounded, poly[0], poly[k], poly[k + 1]);
                        }
                    }
                    else
                    {
                        var centroid = (a + b + c) / 3f;
                        if (VolumeMath.EvaluateVolumeSdf(centroid, mat, vol) <= 0.0 ||
                            VolumeMath.EvaluateVolumeSdf(a, mat, vol) <= 0.0 ||
                            VolumeMath.EvaluateVolumeSdf(b, mat, vol) <= 0.0 ||
                            VolumeMath.EvaluateVolumeSdf(c, mat, vol) <= 0.0)
                        {
                            PushTri(bounded, a, b, c);
                            break;
                        }
                    }
                }
            }
        }

        if (modifiers.Count == 0) return [.. bounded];

        var output = new List<float>(bounded.Count);
        for (var i = 0; i + 8 < bounded.Count; i += 9)
        {
            var centroid = new Vector3(
                (bounded[i] + bounded[i + 3] + bounded[i + 6]) / 3f,
                (bounded[i + 1] + bounded[i + 4] + bounded[i + 7]) / 3f,
                (bounded[i + 2] + bounded[i + 5] + bounded[i + 8]) / 3f);
            var excluded = false;
            foreach (var (_, vol, mat, isExclude) in modifiers)
            {
                if (vol.IsUnbound || VolumeMath.EvaluateVolumeSdf(centroid, mat, vol) <= 0.0)
                {
                    excluded = isExclude;
                }
            }
            if (!excluded)
            {
                for (var k = 0; k < 9; k++) output.Add(bounded[i + k]);
            }
        }
        return [.. output];
    }

    private static void PushTri(List<float> dst, Vector3 a, Vector3 b, Vector3 c)
    {
        dst.Add(a.X); dst.Add(a.Y); dst.Add(a.Z);
        dst.Add(b.X); dst.Add(b.Y); dst.Add(b.Z);
        dst.Add(c.X); dst.Add(c.Y); dst.Add(c.Z);
    }
}
