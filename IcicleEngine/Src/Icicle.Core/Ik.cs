using System.Numerics;
using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>Strongly-typed POD <c>icicle.TwoBoneIk</c> row value.</summary>
public readonly record struct TwoBoneIkData(
    Entity RootJoint,
    Entity MidJoint,
    Entity EndJoint,
    Entity TargetEntity,
    Vector3 TargetPos,
    Entity PoleEntity,
    Vector3 PolePos,
    float Weight,
    bool Enabled)
{
    public static TwoBoneIkData Default => new(
        Entity.None, Entity.None, Entity.None,
        Entity.None, Vector3.Zero,
        Entity.None, new Vector3(0f, 0f, 1f),
        1f, true);
}

/// <summary>Strongly-typed POD <c>icicle.FabrikIk</c> row value.</summary>
public readonly record struct FabrikIkData(
    Entity EndJoint,
    uint ChainLength,
    Entity TargetEntity,
    Vector3 TargetPos,
    uint Iterations,
    float Tolerance,
    float Weight,
    bool Enabled)
{
    public static FabrikIkData Default => new(
        Entity.None, 3u,
        Entity.None, Vector3.Zero,
        10u, 0.001f, 1f, true);
}

/// <summary>
/// General deterministic IK Pose Modifiers (<c>icicle.TwoBoneIk</c> and <c>icicle.FabrikIk</c>)
/// running inside <see cref="TransformPlugin.PoseSetId"/>.
/// </summary>
public static class IkRuntime
{
    public const int MinFabrikChainLength = 2;
    public const int MaxFabrikChainLength = 8;

    private const string TwoBoneIkName = "TwoBoneIk";
    private const string FabrikIkName = "FabrikIk";

    private static readonly ComponentSchema TwoBoneIkSchema = ComponentSchema.Create(
        ("rootJoint", FieldSchema.EntityRef),
        ("midJoint", FieldSchema.EntityRef),
        ("endJoint", FieldSchema.EntityRef),
        ("targetEntity", FieldSchema.EntityRef),
        ("targetPos", FieldSchema.Vec3f),
        ("poleEntity", FieldSchema.EntityRef),
        ("polePos", FieldSchema.Vec3f.Default(new[] { 0f, 0f, 1f })),
        ("weight", FieldSchema.F32.Default(1f).Bounds(min: 0, max: 1).Slider(0, 1)),
        ("enabled", FieldSchema.Bool.Default(true)));

    private static readonly int TbRootOff = TwoBoneIkSchema.GetField("rootJoint").WordOffset;
    private static readonly int TbMidOff = TwoBoneIkSchema.GetField("midJoint").WordOffset;
    private static readonly int TbEndOff = TwoBoneIkSchema.GetField("endJoint").WordOffset;
    private static readonly int TbTargetEntOff = TwoBoneIkSchema.GetField("targetEntity").WordOffset;
    private static readonly int TbTargetPosOff = TwoBoneIkSchema.GetField("targetPos").WordOffset;
    private static readonly int TbPoleEntOff = TwoBoneIkSchema.GetField("poleEntity").WordOffset;
    private static readonly int TbPolePosOff = TwoBoneIkSchema.GetField("polePos").WordOffset;
    private static readonly uint[] TbPolePosMask = TwoBoneIkSchema.GetField("polePos").Field.Mask!;
    private static readonly int TbWeightOff = TwoBoneIkSchema.GetField("weight").WordOffset;
    private static readonly uint TbWeightMask = TwoBoneIkSchema.GetField("weight").Field.Mask![0];
    private static readonly int TbEnabledOff = TwoBoneIkSchema.GetField("enabled").WordOffset;
    private static readonly uint TbEnabledMask = TwoBoneIkSchema.GetField("enabled").Field.Mask![0];

    public static ComponentDefinition<TwoBoneIkData> TwoBoneIk { get; } = ComponentDefinition.Define(
        "icicle.TwoBoneIk",
        TwoBoneIkSchema,
        readRow: static (words, baseWord) => new TwoBoneIkData(
            ReadEntity(words, baseWord + TbRootOff),
            ReadEntity(words, baseWord + TbMidOff),
            ReadEntity(words, baseWord + TbEndOff),
            ReadEntity(words, baseWord + TbTargetEntOff),
            new Vector3(
                BitConverter.UInt32BitsToSingle(words[baseWord + TbTargetPosOff]),
                BitConverter.UInt32BitsToSingle(words[baseWord + TbTargetPosOff + 1]),
                BitConverter.UInt32BitsToSingle(words[baseWord + TbTargetPosOff + 2])),
            ReadEntity(words, baseWord + TbPoleEntOff),
            new Vector3(
                BitConverter.UInt32BitsToSingle(words[baseWord + TbPolePosOff] ^ TbPolePosMask[0]),
                BitConverter.UInt32BitsToSingle(words[baseWord + TbPolePosOff + 1] ^ TbPolePosMask[1]),
                BitConverter.UInt32BitsToSingle(words[baseWord + TbPolePosOff + 2] ^ TbPolePosMask[2])),
            BitConverter.UInt32BitsToSingle(words[baseWord + TbWeightOff] ^ TbWeightMask),
            (words[baseWord + TbEnabledOff] ^ TbEnabledMask) != 0u),
        writeRow: static (Span<uint> words, int baseWord, in TwoBoneIkData v) =>
        {
            WriteEntity(words, baseWord + TbRootOff, v.RootJoint);
            WriteEntity(words, baseWord + TbMidOff, v.MidJoint);
            WriteEntity(words, baseWord + TbEndOff, v.EndJoint);
            WriteEntity(words, baseWord + TbTargetEntOff, v.TargetEntity);
            words[baseWord + TbTargetPosOff] = FieldSchema.FloatToCanonicalBits(v.TargetPos.X);
            words[baseWord + TbTargetPosOff + 1] = FieldSchema.FloatToCanonicalBits(v.TargetPos.Y);
            words[baseWord + TbTargetPosOff + 2] = FieldSchema.FloatToCanonicalBits(v.TargetPos.Z);
            WriteEntity(words, baseWord + TbPoleEntOff, v.PoleEntity);
            words[baseWord + TbPolePosOff] = FieldSchema.FloatToCanonicalBits(v.PolePos.X) ^ TbPolePosMask[0];
            words[baseWord + TbPolePosOff + 1] = FieldSchema.FloatToCanonicalBits(v.PolePos.Y) ^ TbPolePosMask[1];
            words[baseWord + TbPolePosOff + 2] = FieldSchema.FloatToCanonicalBits(v.PolePos.Z) ^ TbPolePosMask[2];
            words[baseWord + TbWeightOff] = FieldSchema.FloatToCanonicalBits(v.Weight) ^ TbWeightMask;
            words[baseWord + TbEnabledOff] = (v.Enabled ? 1u : 0u) ^ TbEnabledMask;
        });

    private static readonly ComponentSchema FabrikIkSchema = ComponentSchema.Create(
        ("endJoint", FieldSchema.EntityRef),
        ("chainLength", FieldSchema.U32.Default(3u).Bounds(min: MinFabrikChainLength, max: MaxFabrikChainLength)),
        ("targetEntity", FieldSchema.EntityRef),
        ("targetPos", FieldSchema.Vec3f),
        ("iterations", FieldSchema.U32.Default(10u).Bounds(min: 1, max: 32)),
        ("tolerance", FieldSchema.F32.Default(0.001f).Bounds(min: 0.0001, max: 1)),
        ("weight", FieldSchema.F32.Default(1f).Bounds(min: 0, max: 1).Slider(0, 1)),
        ("enabled", FieldSchema.Bool.Default(true)));

    private static readonly int FkEndOff = FabrikIkSchema.GetField("endJoint").WordOffset;
    private static readonly int FkLenOff = FabrikIkSchema.GetField("chainLength").WordOffset;
    private static readonly uint FkLenMask = FabrikIkSchema.GetField("chainLength").Field.Mask![0];
    private static readonly int FkTargetEntOff = FabrikIkSchema.GetField("targetEntity").WordOffset;
    private static readonly int FkTargetPosOff = FabrikIkSchema.GetField("targetPos").WordOffset;
    private static readonly int FkIterOff = FabrikIkSchema.GetField("iterations").WordOffset;
    private static readonly uint FkIterMask = FabrikIkSchema.GetField("iterations").Field.Mask![0];
    private static readonly int FkTolOff = FabrikIkSchema.GetField("tolerance").WordOffset;
    private static readonly uint FkTolMask = FabrikIkSchema.GetField("tolerance").Field.Mask![0];
    private static readonly int FkWeightOff = FabrikIkSchema.GetField("weight").WordOffset;
    private static readonly uint FkWeightMask = FabrikIkSchema.GetField("weight").Field.Mask![0];
    private static readonly int FkEnabledOff = FabrikIkSchema.GetField("enabled").WordOffset;
    private static readonly uint FkEnabledMask = FabrikIkSchema.GetField("enabled").Field.Mask![0];

    public static ComponentDefinition<FabrikIkData> FabrikIk { get; } = ComponentDefinition.Define(
        "icicle.FabrikIk",
        FabrikIkSchema,
        readRow: static (words, baseWord) => new FabrikIkData(
            ReadEntity(words, baseWord + FkEndOff),
            words[baseWord + FkLenOff] ^ FkLenMask,
            ReadEntity(words, baseWord + FkTargetEntOff),
            new Vector3(
                BitConverter.UInt32BitsToSingle(words[baseWord + FkTargetPosOff]),
                BitConverter.UInt32BitsToSingle(words[baseWord + FkTargetPosOff + 1]),
                BitConverter.UInt32BitsToSingle(words[baseWord + FkTargetPosOff + 2])),
            words[baseWord + FkIterOff] ^ FkIterMask,
            BitConverter.UInt32BitsToSingle(words[baseWord + FkTolOff] ^ FkTolMask),
            BitConverter.UInt32BitsToSingle(words[baseWord + FkWeightOff] ^ FkWeightMask),
            (words[baseWord + FkEnabledOff] ^ FkEnabledMask) != 0u),
        writeRow: static (Span<uint> words, int baseWord, in FabrikIkData v) =>
        {
            WriteEntity(words, baseWord + FkEndOff, v.EndJoint);
            words[baseWord + FkLenOff] = v.ChainLength ^ FkLenMask;
            WriteEntity(words, baseWord + FkTargetEntOff, v.TargetEntity);
            words[baseWord + FkTargetPosOff] = FieldSchema.FloatToCanonicalBits(v.TargetPos.X);
            words[baseWord + FkTargetPosOff + 1] = FieldSchema.FloatToCanonicalBits(v.TargetPos.Y);
            words[baseWord + FkTargetPosOff + 2] = FieldSchema.FloatToCanonicalBits(v.TargetPos.Z);
            words[baseWord + FkIterOff] = v.Iterations ^ FkIterMask;
            words[baseWord + FkTolOff] = FieldSchema.FloatToCanonicalBits(v.Tolerance) ^ FkTolMask;
            words[baseWord + FkWeightOff] = FieldSchema.FloatToCanonicalBits(v.Weight) ^ FkWeightMask;
            words[baseWord + FkEnabledOff] = (v.Enabled ? 1u : 0u) ^ FkEnabledMask;
        });

    private readonly record struct TwoBoneWork(int Depth, Entity Owner, TwoBoneIkData Data);
    private readonly record struct FabrikWork(int Depth, Entity Owner, FabrikIkData Data);

    [ThreadStatic]
    private static List<TwoBoneWork>? t_twoBoneWork;

    [ThreadStatic]
    private static List<FabrikWork>? t_fabrikWork;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Entity ReadEntity(ReadOnlySpan<uint> words, int offset) =>
        new(words[offset] | ((ulong)words[offset + 1] << 32));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteEntity(Span<uint> words, int offset, Entity e)
    {
        words[offset] = (uint)(e.Raw & 0xFFFF_FFFFUL);
        words[offset + 1] = (uint)(e.Raw >> 32);
    }

    private static int HierarchyDepth(Entity e, Query parents)
    {
        var depth = 0;
        var cur = e;
        while (depth < 64)
        {
            var p = JointPose.ParentOf(parents, cur);
            if (!p.HasValue) break;
            cur = p.Value;
            depth++;
        }
        return depth;
    }

    private static Vector3 DeterministicOrthogonal(Vector3 unitDir)
    {
        var axis = MathF.Abs(unitDir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var perp = Vector3.Cross(unitDir, axis);
        var len = perp.Length();
        return len > 1e-6f ? perp / len : Vector3.UnitZ;
    }

    private static Vector4 FromToRotation(Vector3 fromUnit, Vector3 toUnit, Vector3 fallbackAxis)
    {
        double fx = fromUnit.X, fy = fromUnit.Y, fz = fromUnit.Z;
        double tx = toUnit.X, ty = toUnit.Y, tz = toUnit.Z;
        var dot = fx * tx + fy * ty + fz * tz;
        if (dot >= 0.9999999)
            return new Vector4(0f, 0f, 0f, 1f);
        if (dot <= -0.9999999)
        {
            var ax = fallbackAxis;
            if (ax.LengthSquared() < 1e-8f || MathF.Abs(Vector3.Dot(fromUnit, ax)) > 0.999f)
                ax = DeterministicOrthogonal(fromUnit);
            else
                ax = Vector3.Normalize(ax);
            return new Vector4(ax.X, ax.Y, ax.Z, 0f);
        }

        var cx = fy * tz - fz * ty;
        var cy = fz * tx - fx * tz;
        var cz = fx * ty - fy * tx;
        var cw = 1.0 + dot;
        var inv = 1.0 / Math.Sqrt(cx * cx + cy * cy + cz * cz + cw * cw);
        return new Vector4((float)(cx * inv), (float)(cy * inv), (float)(cz * inv), (float)(cw * inv));
    }

    private static void ApplyWorldDeltaRotation(
        Entity joint,
        in Vector4 worldDeltaQ,
        float weight,
        in JointPose pose,
        Query globals,
        Span<float> curMat,
        Span<float> rotMat,
        Span<float> parentMat,
        Span<float> origRotSpan,
        Span<float> targetRotSpan,
        Span<float> slerpOut)
    {
        if (!pose.TryGetLocal(joint, out var local) || !JointPose.TryGetGlobal(globals, joint, curMat)) return;

        double qx = worldDeltaQ.X, qy = worldDeltaQ.Y, qz = worldDeltaQ.Z, qw = worldDeltaQ.W;
        double xx = qx * qx, yy = qy * qy, zz = qz * qz;
        double xy = qx * qy, xz = qx * qz, yz = qy * qz;
        double wx = qw * qx, wy = qw * qy, wz = qw * qz;

        double r00 = 1.0 - 2.0 * (yy + zz), r01 = 2.0 * (xy - wz), r02 = 2.0 * (xz + wy);
        double r10 = 2.0 * (xy + wz), r11 = 1.0 - 2.0 * (xx + zz), r12 = 2.0 * (yz - wx);
        double r20 = 2.0 * (xz - wy), r21 = 2.0 * (yz + wx), r22 = 1.0 - 2.0 * (xx + yy);

        // Rotate upper-left 3x3 basis by worldDeltaQ while keeping world translation unchanged.
        for (var col = 0; col < 3; col++)
        {
            double c0 = curMat[col], c1 = curMat[4 + col], c2 = curMat[8 + col];
            rotMat[col] = (float)(r00 * c0 + r01 * c1 + r02 * c2);
            rotMat[4 + col] = (float)(r10 * c0 + r11 * c1 + r12 * c2);
            rotMat[8 + col] = (float)(r20 * c0 + r21 * c1 + r22 * c2);
        }
        rotMat[3] = curMat[3];
        rotMat[7] = curMat[7];
        rotMat[11] = curMat[11];

        // Transform.scale stays untouched, so the decomposition keeps its signs.
        var hasParent = pose.TryGetParentGlobal(joint, parentMat);
        var decomposed = TransformMath.TransformUnder(
            rotMat,
            hasParent ? parentMat : ReadOnlySpan<float>.Empty,
            scaleSigns: local.Scale);
        if (!decomposed.HasValue) return;

        var targetRot = decomposed.Value.Rotation;
        if (weight < 1f)
        {
            origRotSpan[0] = local.Rotation.X;
            origRotSpan[1] = local.Rotation.Y;
            origRotSpan[2] = local.Rotation.Z;
            origRotSpan[3] = local.Rotation.W;
            targetRotSpan[0] = targetRot.X;
            targetRotSpan[1] = targetRot.Y;
            targetRotSpan[2] = targetRot.Z;
            targetRotSpan[3] = targetRot.W;
            AnimationCodec.Slerp(origRotSpan, targetRotSpan, weight, slerpOut);
            targetRot = new Vector4(slerpOut[0], slerpOut[1], slerpOut[2], slerpOut[3]);
        }

        pose.Rotate(joint, targetRot);
    }

    internal static SystemDefinition CreateTwoBoneIkSystem() => SystemDefinition.Define(
        AnimationPlugin.TwoBoneIkSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.PoseSetId],
        before: [AnimationPlugin.FabrikIkSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["iks"] = SystemParam.Query([QueryTerm.Read(TwoBoneIk)]),
            ["nodes"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]),
            ["globals"] = SystemParam.Query([QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["hierarchy"] = SystemParam.Hierarchy(),
        },
        run: static ctx =>
        {
            var nodes = ctx.Query("nodes");
            var globals = ctx.Query("globals");
            var parents = ctx.Query("parents");
            var hier = ctx.Hierarchy;
            var work = t_twoBoneWork ??= [];
            work.Clear();

            ctx.Query("iks").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(TwoBoneIk, out var col)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var d = col.Get<TwoBoneIkData>(row);
                    if (!d.Enabled) continue;
                    JointPose.RequireFinite(TwoBoneIkName, entities[row], "weight", d.Weight);
                    if (d.Weight <= 0f || d.RootJoint.IsNone || d.MidJoint.IsNone || d.EndJoint.IsNone)
                        continue;
                    var depth = HierarchyDepth(d.RootJoint, parents);
                    work.Add(new TwoBoneWork(depth, entities[row], d));
                }
            });

            if (work.Count == 0) return;
            work.Sort(static (a, b) =>
            {
                var cmp = a.Depth.CompareTo(b.Depth);
                return cmp != 0 ? cmp : a.Owner.Raw.CompareTo(b.Owner.Raw);
            });

            var pose = new JointPose(nodes, globals, parents, hier);
            Span<float> curMat = stackalloc float[12];
            Span<float> rotMat = stackalloc float[12];
            Span<float> parentMat = stackalloc float[12];
            Span<float> origRot = stackalloc float[4];
            Span<float> targetRot = stackalloc float[4];
            Span<float> slerpOut = stackalloc float[4];

            for (var i = 0; i < work.Count; i++)
            {
                var owner = work[i].Owner;
                var d = work[i].Data;
                var weight = Math.Clamp(d.Weight, 0f, 1f);
                if (weight <= 0f) continue;

                if (!JointPose.TryGetWorldPosition(globals, d.RootJoint, out var pRoot) ||
                    !JointPose.TryGetWorldPosition(globals, d.MidJoint, out var pMid) ||
                    !JointPose.TryGetWorldPosition(globals, d.EndJoint, out var pEnd))
                    continue;
                JointPose.RequireFinite(TwoBoneIkName, owner, "rootJoint position", pRoot);
                JointPose.RequireFinite(TwoBoneIkName, owner, "midJoint position", pMid);
                JointPose.RequireFinite(TwoBoneIkName, owner, "endJoint position", pEnd);

                var targetFromEntity = JointPose.TryGetWorldPosition(globals, d.TargetEntity, out var tEntPos);
                var target = targetFromEntity ? tEntPos : d.TargetPos;
                JointPose.RequireFinite(TwoBoneIkName, owner, targetFromEntity ? "targetEntity position" : "targetPos", target);

                var poleFromEntity = JointPose.TryGetWorldPosition(globals, d.PoleEntity, out var pEntPos);
                var pole = poleFromEntity ? pEntPos : d.PolePos;
                JointPose.RequireFinite(TwoBoneIkName, owner, poleFromEntity ? "poleEntity position" : "polePos", pole);

                var vA = pMid - pRoot;
                var vB = pEnd - pMid;
                double lenA = vA.Length();
                double lenB = vB.Length();
                JointPose.RequireFinite(TwoBoneIkName, owner, "bone length", (float)lenA, (float)lenB);
                if (lenA < 1e-6 || lenB < 1e-6) continue;

                var curDirA = new Vector3((float)(vA.X / lenA), (float)(vA.Y / lenA), (float)(vA.Z / lenA));
                var vT = target - pRoot;
                double rawDist = vT.Length();
                JointPose.RequireFinite(TwoBoneIkName, owner, "target distance", (float)rawDist);
                var dirT = rawDist > 1e-6
                    ? new Vector3((float)(vT.X / rawDist), (float)(vT.Y / rawDist), (float)(vT.Z / rawDist))
                    : curDirA;

                var minDist = Math.Abs(lenA - lenB) + 1e-5;
                var maxDist = (lenA + lenB) - 1e-5;
                if (minDist > maxDist) minDist = maxDist = lenA + lenB;
                var clampedDist = Math.Clamp(rawDist, minDist, maxDist);

                // Resolve bend plane perpendicular to dirT oriented toward the pole; a pole on the target line keeps the current bend.
                var vPole = pole - pRoot;
                var polePerp = vPole - Vector3.Dot(vPole, dirT) * dirT;
                var polePerpSq = polePerp.LengthSquared();
                JointPose.RequireFinite(TwoBoneIkName, owner, "pole distance", polePerpSq);
                Vector3 bendDir;
                if (polePerpSq > 1e-10f)
                {
                    bendDir = Vector3.Normalize(polePerp);
                }
                else
                {
                    var curPerp = vA - Vector3.Dot(vA, dirT) * dirT;
                    var curPerpSq = curPerp.LengthSquared();
                    JointPose.RequireFinite(TwoBoneIkName, owner, "midJoint distance", curPerpSq);
                    bendDir = curPerpSq > 1e-10f ? Vector3.Normalize(curPerp) : DeterministicOrthogonal(dirT);
                }
                var planeNormal = Vector3.Cross(dirT, bendDir);

                var cosAngleA = Math.Clamp(
                    (lenA * lenA + clampedDist * clampedDist - lenB * lenB) / (2.0 * lenA * clampedDist),
                    -1.0,
                    1.0);
                var sinAngleA = Math.Sqrt(Math.Max(0.0, 1.0 - cosAngleA * cosAngleA));

                var desiredDirA = Vector3.Normalize(
                    new Vector3(
                        (float)(dirT.X * cosAngleA + bendDir.X * sinAngleA),
                        (float)(dirT.Y * cosAngleA + bendDir.Y * sinAngleA),
                        (float)(dirT.Z * cosAngleA + bendDir.Z * sinAngleA)));
                var desiredMid = pRoot + desiredDirA * (float)lenA;
                var desiredEnd = pRoot + dirT * (float)clampedDist;
                var desiredVecB = desiredEnd - desiredMid;
                if (desiredVecB.LengthSquared() < 1e-12f) continue;
                var desiredDirB = Vector3.Normalize(desiredVecB);

                var qRootDelta = FromToRotation(curDirA, desiredDirA, planeNormal);
                ApplyWorldDeltaRotation(
                    d.RootJoint, in qRootDelta, weight,
                    pose, globals,
                    curMat, rotMat, parentMat, origRot, targetRot, slerpOut);

                if (!JointPose.TryGetWorldPosition(globals, d.MidJoint, out var updatedMid) ||
                    !JointPose.TryGetWorldPosition(globals, d.EndJoint, out var updatedEnd))
                    continue;

                var curVecB = updatedEnd - updatedMid;
                if (curVecB.LengthSquared() < 1e-12f) continue;
                var curDirB = Vector3.Normalize(curVecB);

                var qMidDelta = FromToRotation(curDirB, desiredDirB, planeNormal);
                ApplyWorldDeltaRotation(
                    d.MidJoint, in qMidDelta, weight,
                    pose, globals,
                    curMat, rotMat, parentMat, origRot, targetRot, slerpOut);
            }
        });

    internal static SystemDefinition CreateFabrikIkSystem() => SystemDefinition.Define(
        AnimationPlugin.FabrikIkSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.PoseSetId],
        after: [AnimationPlugin.TwoBoneIkSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["iks"] = SystemParam.Query([QueryTerm.Read(FabrikIk)]),
            ["nodes"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]),
            ["globals"] = SystemParam.Query([QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["hierarchy"] = SystemParam.Hierarchy(),
        },
        run: static ctx =>
        {
            var nodes = ctx.Query("nodes");
            var globals = ctx.Query("globals");
            var parents = ctx.Query("parents");
            var hier = ctx.Hierarchy;
            var work = t_fabrikWork ??= [];
            work.Clear();

            ctx.Query("iks").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(FabrikIk, out var col)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var d = col.Get<FabrikIkData>(row);
                    if (!d.Enabled) continue;
                    JointPose.RequireFinite(FabrikIkName, entities[row], "weight", d.Weight);
                    JointPose.RequireFinite(FabrikIkName, entities[row], "tolerance", d.Tolerance);
                    if (d.Weight <= 0f || d.EndJoint.IsNone) continue;
                    var bones = Math.Clamp((int)d.ChainLength, MinFabrikChainLength, MaxFabrikChainLength);
                    var chainRoot = d.EndJoint;
                    for (var b = 0; b < bones; b++)
                    {
                        var p = JointPose.ParentOf(parents, chainRoot);
                        if (!p.HasValue) break;
                        chainRoot = p.Value;
                    }
                    var depth = HierarchyDepth(chainRoot, parents);
                    work.Add(new FabrikWork(depth, entities[row], d));
                }
            });

            if (work.Count == 0) return;
            work.Sort(static (a, b) =>
            {
                var cmp = a.Depth.CompareTo(b.Depth);
                return cmp != 0 ? cmp : a.Owner.Raw.CompareTo(b.Owner.Raw);
            });

            var pose = new JointPose(nodes, globals, parents, hier);
            Span<Entity> chain = stackalloc Entity[MaxFabrikChainLength + 1];
            Span<Vector3> pos = stackalloc Vector3[MaxFabrikChainLength + 1];
            Span<float> lengths = stackalloc float[MaxFabrikChainLength];
            Span<float> curMat = stackalloc float[12];
            Span<float> rotMat = stackalloc float[12];
            Span<float> parentMat = stackalloc float[12];
            Span<float> origRot = stackalloc float[4];
            Span<float> targetRot = stackalloc float[4];
            Span<float> slerpOut = stackalloc float[4];

            for (var wi = 0; wi < work.Count; wi++)
            {
                var owner = work[wi].Owner;
                var d = work[wi].Data;
                var weight = Math.Clamp(d.Weight, 0f, 1f);
                if (weight <= 0f) continue;

                var wantBones = Math.Clamp((int)d.ChainLength, MinFabrikChainLength, MaxFabrikChainLength);
                var revCount = 0;
                var cur = d.EndJoint;
                while (revCount <= wantBones)
                {
                    if (!JointPose.TryGetWorldPosition(globals, cur, out _)) break;
                    chain[revCount++] = cur;
                    if (revCount > wantBones) break;
                    var p = JointPose.ParentOf(parents, cur);
                    if (!p.HasValue) break;
                    cur = p.Value;
                }
                if (revCount < 2) continue;

                // Reverse so chain[0] is the root of the IK chain and chain[boneCount] is endJoint.
                var jointCount = revCount;
                var boneCount = jointCount - 1;
                for (var a = 0; a < jointCount / 2; a++)
                {
                    (chain[a], chain[jointCount - 1 - a]) = (chain[jointCount - 1 - a], chain[a]);
                }

                var valid = true;
                for (var j = 0; j < jointCount; j++)
                {
                    if (!JointPose.TryGetWorldPosition(globals, chain[j], out pos[j]))
                    {
                        valid = false;
                        break;
                    }
                    JointPose.RequireFinite(FabrikIkName, owner, "chain joint position", pos[j]);
                }
                if (!valid) continue;

                var totalLength = 0f;
                for (var b = 0; b < boneCount; b++)
                {
                    var len = Vector3.Distance(pos[b], pos[b + 1]);
                    JointPose.RequireFinite(FabrikIkName, owner, "bone length", len);
                    if (len < 1e-6f) { valid = false; break; }
                    lengths[b] = len;
                    totalLength += len;
                }
                if (!valid) continue;
                JointPose.RequireFinite(FabrikIkName, owner, "chain length", totalLength);

                var targetFromEntity = JointPose.TryGetWorldPosition(globals, d.TargetEntity, out var tEntPos);
                var target = targetFromEntity ? tEntPos : d.TargetPos;
                JointPose.RequireFinite(FabrikIkName, owner, targetFromEntity ? "targetEntity position" : "targetPos", target);
                var rootOrigin = pos[0];
                var toTarget = target - rootOrigin;
                var distToTarget = toTarget.Length();
                JointPose.RequireFinite(FabrikIkName, owner, "target distance", distToTarget);
                var fallbackDir = boneCount > 0 ? Vector3.Normalize(pos[1] - pos[0]) : Vector3.UnitY;

                if (distToTarget >= totalLength)
                {
                    var dir = distToTarget > 1e-6f ? toTarget / distToTarget : fallbackDir;
                    for (var b = 0; b < boneCount; b++)
                        pos[b + 1] = pos[b] + dir * lengths[b];
                }
                else
                {
                    var tol = Math.Clamp(d.Tolerance, 0.0001f, 1f);
                    var tolSq = tol * tol;
                    var maxIters = Math.Clamp((int)d.Iterations, 1, 32);

                    // Break straight-line collinearity deterministically so backward/forward FABRIK converges.
                    if (Vector3.DistanceSquared(pos[boneCount], target) > tolSq && boneCount >= 2)
                    {
                        var axis = distToTarget > 1e-6f ? toTarget / distToTarget : fallbackDir;
                        var maxPerpSq = 0f;
                        for (var j = 1; j < jointCount; j++)
                        {
                            var rel = pos[j] - rootOrigin;
                            var perp = rel - Vector3.Dot(rel, axis) * axis;
                            var psq = perp.LengthSquared();
                            if (psq > maxPerpSq) maxPerpSq = psq;
                        }
                        if (maxPerpSq < 1e-8f)
                        {
                            var nudge = DeterministicOrthogonal(axis) * (lengths[0] * 0.1f);
                            pos[1] += nudge;
                        }
                    }

                    for (var iter = 0; iter < maxIters; iter++)
                    {
                        if (Vector3.DistanceSquared(pos[boneCount], target) <= tolSq) break;

                        // Backward pass: pin end-effector to target.
                        pos[boneCount] = target;
                        for (var b = boneCount - 1; b >= 0; b--)
                        {
                            var delta = pos[b] - pos[b + 1];
                            var len = delta.Length();
                            var dir = len > 1e-7f ? delta / len : fallbackDir;
                            pos[b] = pos[b + 1] + dir * lengths[b];
                        }

                        // Forward pass: pin root back to rootOrigin.
                        pos[0] = rootOrigin;
                        for (var b = 0; b < boneCount; b++)
                        {
                            var delta = pos[b + 1] - pos[b];
                            var len = delta.Length();
                            var dir = len > 1e-7f ? delta / len : fallbackDir;
                            pos[b + 1] = pos[b] + dir * lengths[b];
                        }
                    }
                }

                // Apply top-down local rotations with PlaceSubtree to preserve exact bone lengths and subtree consistency.
                for (var b = 0; b < boneCount; b++)
                {
                    if (!JointPose.TryGetWorldPosition(globals, chain[b], out var curA) ||
                        !JointPose.TryGetWorldPosition(globals, chain[b + 1], out var curB))
                        break;
                    var curVec = curB - curA;
                    var desVec = pos[b + 1] - pos[b];
                    if (curVec.LengthSquared() < 1e-12f || desVec.LengthSquared() < 1e-12f) continue;

                    var curDir = Vector3.Normalize(curVec);
                    var desDir = Vector3.Normalize(desVec);
                    var fallbackAxis = DeterministicOrthogonal(curDir);
                    var qDelta = FromToRotation(curDir, desDir, fallbackAxis);
                    ApplyWorldDeltaRotation(
                        chain[b], in qDelta, weight,
                        pose, globals,
                        curMat, rotMat, parentMat, origRot, targetRot, slerpOut);
                }
            }
        });
}
