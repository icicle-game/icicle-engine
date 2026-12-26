using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Domain volume systems (<c>PhysicsVolume</c>, <c>BlockingVolume</c>) and NavMesh volume triangle clipping.</summary>
public static class PhysicsVolumes
{
    public const string ApplySystemId = "icicle.physics.volumes";
    public const string BlockingSystemId = "icicle.physics.blocking_volumes";

    internal readonly record struct ActivePhysicsVolume(
        Entity Entity,
        VolumeData Volume,
        float[] Matrix,
        Vector3 Gravity,
        float GravityScale,
        float LinearDrag,
        float AngularDrag,
        Vector3 Force,
        float Buoyancy,
        PhysicsVolumeFlags Flags,
        uint FilterMask);

    private static readonly ColumnField<uint> ColliderLayers = PhysicsComponents.Collider.Schema.Column<uint>("layers");
    private static readonly ColumnField<uint> Collider2DLayers = PhysicsComponents.Collider2D.Schema.Column<uint>("layers");

    private static float[] MatrixOf(RowCursor row)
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

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static void EvaluateBodies(
        PhysicsSyncState sync,
        Vector3 wg,
        Chunk chunk,
        int from,
        int to,
        ComponentDefinition rbDef,
        ComponentDefinition colDef,
        in ColumnField<uint> layersField,
        bool planar)
    {
        if (!chunk.TryGetColumn(rbDef, out var rbCol) || !chunk.TryGetColumn(CoreComponents.Transform, out var tfCol)) return;
        var hasCol = chunk.TryGetColumn(colDef, out var colCol);
        var entities = chunk.Entities;
        var active = sync.ActiveVolumes;
        for (var row = from; row < to; row++)
        {
            if (rbCol.Get(PhysicsStep.RbKind, row) != (uint)RigidBodyKind.Dynamic) continue;
            var layers = hasCol ? colCol.Get(layersField, row) : PhysicsConstants.AllLayers;
            var pos = tfCol.Get(PhysicsStep.TfTranslation, row);
            if (planar) pos.Z = 0f;

            var baseGravScale = rbCol.Get(PhysicsStep.RbGravityScale, row);
            var effGrav = wg * baseGravScale;
            var extraAccel = Vector3.Zero;
            var linDrag = 0f;
            var angDrag = 0f;
            var touched = false;

            foreach (var av in active)
            {
                if ((layers & av.FilterMask) == 0u) continue;
                var w = (float)VolumeMath.EvaluateVolumeWeight(pos, av.Matrix, av.Volume);
                if (w <= 0f) continue;
                touched = true;
                var targetGrav = (av.Flags & PhysicsVolumeFlags.OverrideGravity) != 0
                    ? av.Gravity
                    : wg * (av.GravityScale * baseGravScale);
                effGrav = Vector3.Lerp(effGrav, targetGrav, w);
                if ((av.Flags & PhysicsVolumeFlags.Fluid) != 0 && av.Buoyancy > 0f)
                {
                    extraAccel -= wg * (av.Buoyancy * w);
                }
                extraAccel += av.Force * w;
                linDrag = Lerp(linDrag, av.LinearDrag, w);
                angDrag = Lerp(angDrag, av.AngularDrag, w);
            }

            if (!touched) continue;
            sync.VolumeOverrides[entities[row]] = new BodyDynamicProperties(
                GravityScale: baseGravScale,
                LinearDamping: MathF.Max(0f, rbCol.Get(PhysicsStep.RbLinearDamping, row) + linDrag),
                AngularDamping: MathF.Max(0f, rbCol.Get(PhysicsStep.RbAngularDamping, row) + angDrag),
                OverrideGravity: true,
                CustomGravity: effGrav,
                ExtraAcceleration: extraAccel);
        }
    }

    private static void EvaluateCharacters(PhysicsSyncState sync, Vector3 wg, Chunk chunk, int from, int to, ComponentDefinition ccDef, bool planar)
    {
        if (!chunk.TryGetColumn(ccDef, out var ccCol) || !chunk.TryGetColumn(CoreComponents.Transform, out var tfCol)) return;
        var entities = chunk.Entities;
        var active = sync.ActiveVolumes;
        for (var row = from; row < to; row++)
        {
            var layers = ccCol.Get(PhysicsStep.CcLayers, row);
            var pos = tfCol.Get(PhysicsStep.TfTranslation, row);
            if (planar) pos.Z = 0f;

            var accel = Vector3.Zero;
            var linDrag = 0f;
            var touched = false;
            foreach (var av in active)
            {
                if ((av.Flags & PhysicsVolumeFlags.AffectCharacters) == 0) continue;
                if ((layers & av.FilterMask) == 0u) continue;
                var w = (float)VolumeMath.EvaluateVolumeWeight(pos, av.Matrix, av.Volume);
                if (w <= 0f) continue;
                touched = true;
                if ((av.Flags & PhysicsVolumeFlags.Fluid) != 0 && av.Buoyancy > 0f)
                {
                    accel -= wg * (av.Buoyancy * w);
                }
                accel += av.Force * w;
                linDrag = Lerp(linDrag, av.LinearDrag, w);
            }

            if (touched) sync.CharacterVolumeForces[entities[row]] = (accel, linDrag);
        }
    }

    /// <summary>
    /// Evaluates active <c>PhysicsVolume</c> regions in ascending <c>(priority, entity)</c> order and
    /// stores per-body dynamic overrides for in-place update during <see cref="PhysicsStep.PrepareSystem"/>
    /// (zero body fingerprint rebuilds), plus per-character acceleration and drag that the backend
    /// integrates each step without touching <c>CharacterMove</c>.
    /// </summary>
    public static SystemDefinition ApplyPhysicsVolumesSystem { get; } = SystemDefinition.Define(
        ApplySystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsVolumeSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["state"] = SystemParam.Res(PhysicsResources.SyncState),
            ["gravity"] = SystemParam.Res(PhysicsResources.Gravity),
            ["volumes"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.PhysicsVolume),
                QueryTerm.Read(VolumeComponents.Volume),
                QueryTerm.Read(CoreComponents.GlobalTransform),
                QueryTerm.Read(CoreComponents.Transform),
            ]),
            ["bodies"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.RigidBody),
                QueryTerm.Opt(PhysicsComponents.Collider),
                QueryTerm.Read(CoreComponents.Transform),
            ]),
            ["bodies2d"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.RigidBody2D),
                QueryTerm.Opt(PhysicsComponents.Collider2D),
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
            sync.VolumeOverrides.Clear();
            sync.CharacterVolumeForces.Clear();
            var volQuery = ctx.Query("volumes");
            if (!volQuery.Any()) return;

            var active = sync.ActiveVolumes;
            active.Clear();
            volQuery.ForEach((e, r) =>
            {
                var vol = VolumeData.FromRecord(r.Read(VolumeComponents.Volume)!);
                if (!vol.IsEnabled) return;
                var pv = r.Read(PhysicsComponents.PhysicsVolume)!;
                var g = (float[])pv["gravity"]!;
                var f = (float[])pv["force"]!;
                active.Add(new ActivePhysicsVolume(
                    e,
                    vol,
                    MatrixOf(r),
                    new Vector3(g[0], g[1], g[2]),
                    (float)pv["gravityScale"]!,
                    (float)pv["linearDrag"]!,
                    (float)pv["angularDrag"]!,
                    new Vector3(f[0], f[1], f[2]),
                    (float)pv["buoyancy"]!,
                    (PhysicsVolumeFlags)(uint)pv["flags"]!,
                    (uint)pv["filterMask"]!));
            });

            if (active.Count == 0) return;
            active.Sort(static (a, b) =>
            {
                var c = a.Volume.Priority.CompareTo(b.Volume.Priority);
                return c != 0 ? c : a.Entity.Raw.CompareTo(b.Entity.Raw);
            });

            var wg = PhysicsStep.GravityValue.Read(ctx.ReadResourceWords("gravity"), 0);

            ctx.Query("bodies").ForEachChunk((chunk, from, to) =>
                EvaluateBodies(sync, wg, chunk, from, to, PhysicsComponents.RigidBody, PhysicsComponents.Collider, ColliderLayers, false));
            ctx.Query("bodies2d").ForEachChunk((chunk, from, to) =>
                EvaluateBodies(sync, wg, chunk, from, to, PhysicsComponents.RigidBody2D, PhysicsComponents.Collider2D, Collider2DLayers, true));
            ctx.Query("characters").ForEachChunk((chunk, from, to) =>
                EvaluateCharacters(sync, wg, chunk, from, to, PhysicsComponents.CharacterController, false));
            ctx.Query("characters2d").ForEachChunk((chunk, from, to) =>
                EvaluateCharacters(sync, wg, chunk, from, to, PhysicsComponents.CharacterController2D, true));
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
        run: static ctx =>
        {
            ctx.Query("blockers").ForEach((_, r) =>
            {
                var vol = VolumeData.FromRecord(r.Read(VolumeComponents.Volume)!);
                var kind = r.GetField<string>(PhysicsComponents.RigidBody, "kind");
                if (!string.Equals(kind, "static", StringComparison.Ordinal))
                {
                    r.SetField(PhysicsComponents.RigidBody, "kind", "static");
                }

                var colShape = r.GetField<string>(PhysicsComponents.Collider, "shape");
                var colHe = r.GetField<float[]>(PhysicsComponents.Collider, "halfExtents");
                var colRadius = r.GetField<float>(PhysicsComponents.Collider, "radius");
                var colHalfH = r.GetField<float>(PhysicsComponents.Collider, "halfHeight");
                var needsSync =
                    !string.Equals(colShape, vol.Shape, StringComparison.Ordinal) ||
                    colHe[0] != vol.HalfExtents.X ||
                    colHe[1] != vol.HalfExtents.Y ||
                    colHe[2] != vol.HalfExtents.Z ||
                    colRadius != vol.Radius ||
                    colHalfH != vol.HalfHeight;
                if (needsSync)
                {
                    r.SetField(PhysicsComponents.Collider, "shape", vol.Shape);
                    r.SetField(PhysicsComponents.Collider, "halfExtents", new[] { vol.HalfExtents.X, vol.HalfExtents.Y, vol.HalfExtents.Z });
                    r.SetField(PhysicsComponents.Collider, "radius", vol.Radius);
                    r.SetField(PhysicsComponents.Collider, "halfHeight", vol.HalfHeight);
                }
            });
        });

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

    /// <summary>Clips and filters world-space triangle floats against enabled <c>NavBoundsVolume</c> and <c>NavModifierVolume</c> entities.</summary>
    public static float[] FilterNavTrianglesByVolumes(World world, ReadOnlySpan<float> raw)
    {
        ArgumentNullException.ThrowIfNull(world);
        var bounds = new List<(Entity Entity, VolumeData Volume, float[] Matrix)>();
        var modifiers = new List<(Entity Entity, VolumeData Volume, float[] Matrix, bool Exclude)>();

        foreach (var arch in world.Archetypes)
        {
            if (!arch.Has(VolumeComponents.Volume)) continue;
            var isBound = arch.Has(PhysicsComponents.NavBoundsVolume);
            var isMod = arch.Has(PhysicsComponents.NavModifierVolume);
            if (!isBound && !isMod) continue;

            foreach (var chunk in arch.Chunks)
            {
                foreach (var e in chunk.Entities)
                {
                    var vRec = world.Get(e, VolumeComponents.Volume);
                    if (vRec is null) continue;
                    var vol = VolumeData.FromRecord(vRec);
                    if (!vol.IsEnabled) continue;
                    var mat = VolumeMath.MatrixOf(world, e);
                    if (isBound) bounds.Add((e, vol, mat));
                    if (isMod)
                    {
                        var mRec = world.Get(e, PhysicsComponents.NavModifierVolume);
                        if (mRec is not null)
                        {
                            modifiers.Add((e, vol, mat, string.Equals((string)mRec["mode"]!, "exclude", StringComparison.Ordinal)));
                        }
                    }
                }
            }
        }

        if (bounds.Count == 0 && modifiers.Count == 0) return raw.ToArray();
        bounds.Sort(static (x, y) => x.Entity.Raw.CompareTo(y.Entity.Raw));
        modifiers.Sort(static (x, y) =>
        {
            var c = x.Volume.Priority.CompareTo(y.Volume.Priority);
            return c != 0 ? c : x.Entity.Raw.CompareTo(y.Entity.Raw);
        });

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
                foreach (var (_, vol, mat) in bounds)
                {
                    if (string.Equals(vol.Shape, "box", StringComparison.Ordinal))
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
