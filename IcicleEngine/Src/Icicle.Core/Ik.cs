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

    private static readonly int TxRotOff = CoreComponents.Transform.Schema.GetField("rotation").WordOffset;
    private static readonly uint TxRotWMask = CoreComponents.Transform.Schema.GetField("rotation").Field.Mask![3];
    private static readonly int TxScaleOff = CoreComponents.Transform.Schema.GetField("scale").WordOffset;
    private static readonly uint TxScaleXMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask![0];
    private static readonly uint TxScaleYMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask![1];
    private static readonly uint TxScaleZMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask![2];
    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;
    private static readonly int ChildOfParentOff = CoreComponents.ChildOf.Schema.GetField("parent").WordOffset;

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

    private static Entity? ParentOf(Entity e, Query parents, ref RowLocation loc)
    {
        if (!parents.Locate(e, ref loc) || loc.Chunk is null) return null;
        var slot = loc.Chunk.Archetype.ChildOfSlot;
        if (slot < 0) return null;
        var col = loc.Chunk.GetColumn(slot);
        var p = ReadEntity(col.Words, loc.Row * col.StrideWords + ChildOfParentOff);
        return p.IsNone ? null : p;
    }

    private static int HierarchyDepth(Entity e, Query parents, ref RowLocation loc)
    {
        var depth = 0;
        var cur = e;
        while (depth < 64)
        {
            var p = ParentOf(cur, parents, ref loc);
            if (!p.HasValue) break;
            cur = p.Value;
            depth++;
        }
        return depth;
    }

    private static bool TryCopyGlobalMatrix(Query globals, Entity e, ref RowLocation loc, Span<float> dst)
    {
        if (e.IsNone || !globals.Locate(e, ref loc) || loc.Chunk is null) return false;
        var gSlot = loc.Chunk.Archetype.GlobalTransformSlot;
        if (gSlot < 0) return false;
        var gCol = loc.Chunk.GetColumn(gSlot);
        gCol.Floats.Slice(loc.Row * gCol.StrideWords + GtMatrixOff, 12).CopyTo(dst);
        return true;
    }

    private static bool TryGetWorldPosition(Query globals, Entity e, ref RowLocation loc, out Vector3 pos)
    {
        if (e.IsNone || !globals.Locate(e, ref loc) || loc.Chunk is null)
        {
            pos = default;
            return false;
        }
        var gSlot = loc.Chunk.Archetype.GlobalTransformSlot;
        if (gSlot < 0)
        {
            pos = default;
            return false;
        }
        var gCol = loc.Chunk.GetColumn(gSlot);
        var b = loc.Row * gCol.StrideWords + GtMatrixOff;
        var m = gCol.Floats;
        pos = new Vector3(m[b + 3], m[b + 7], m[b + 11]);
        return true;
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
        Query nodes,
        Query globals,
        Query parents,
        IHierarchy hierarchy,
        ref RowLocation nLoc,
        ref RowLocation gLoc,
        ref RowLocation pLoc,
        Span<float> curMat,
        Span<float> rotMat,
        Span<float> parentMat,
        Span<float> origRotSpan,
        Span<float> targetRotSpan,
        Span<float> slerpOut)
    {
        if (!nodes.Locate(joint, ref nLoc) || nLoc.Chunk is null) return;
        var chunk = nLoc.Chunk;
        var tSlot = chunk.Archetype.TransformSlot;
        var gSlot = chunk.Archetype.GlobalTransformSlot;
        if (tSlot < 0 || gSlot < 0) return;

        var tCol = chunk.GetColumn(tSlot);
        var gCol = chunk.GetColumn(gSlot);
        gCol.Floats.Slice(nLoc.Row * gCol.StrideWords + GtMatrixOff, 12).CopyTo(curMat);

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

        var parentEnt = ParentOf(joint, parents, ref pLoc);
        var hasParent = parentEnt.HasValue && TryCopyGlobalMatrix(globals, parentEnt.Value, ref gLoc, parentMat);
        var tWords = tCol.Words;
        var rowBase = nLoc.Row * tCol.StrideWords;
        var scaleBase = rowBase + TxScaleOff;
        var scaleX = BitConverter.UInt32BitsToSingle(tWords[scaleBase] ^ TxScaleXMask);
        var scaleY = BitConverter.UInt32BitsToSingle(tWords[scaleBase + 1] ^ TxScaleYMask);
        var scaleZ = BitConverter.UInt32BitsToSingle(tWords[scaleBase + 2] ^ TxScaleZMask);
        if (!TryDecomposeLocalRotationWithScaleSigns(
                rotMat,
                hasParent ? parentMat : ReadOnlySpan<float>.Empty,
                scaleX, scaleY, scaleZ,
                out var targetRot))
            return;

        var rotBase = rowBase + TxRotOff;
        if (weight < 1f)
        {
            origRotSpan[0] = BitConverter.UInt32BitsToSingle(tWords[rotBase]);
            origRotSpan[1] = BitConverter.UInt32BitsToSingle(tWords[rotBase + 1]);
            origRotSpan[2] = BitConverter.UInt32BitsToSingle(tWords[rotBase + 2]);
            origRotSpan[3] = BitConverter.UInt32BitsToSingle(tWords[rotBase + 3] ^ TxRotWMask);
            targetRotSpan[0] = targetRot.X;
            targetRotSpan[1] = targetRot.Y;
            targetRotSpan[2] = targetRot.Z;
            targetRotSpan[3] = targetRot.W;
            AnimationCodec.Slerp(origRotSpan, targetRotSpan, weight, slerpOut);
            tWords[rotBase] = FieldSchema.FloatToCanonicalBits(slerpOut[0]);
            tWords[rotBase + 1] = FieldSchema.FloatToCanonicalBits(slerpOut[1]);
            tWords[rotBase + 2] = FieldSchema.FloatToCanonicalBits(slerpOut[2]);
            tWords[rotBase + 3] = FieldSchema.FloatToCanonicalBits(slerpOut[3]) ^ TxRotWMask;
        }
        else
        {
            tWords[rotBase] = FieldSchema.FloatToCanonicalBits(targetRot.X);
            tWords[rotBase + 1] = FieldSchema.FloatToCanonicalBits(targetRot.Y);
            tWords[rotBase + 2] = FieldSchema.FloatToCanonicalBits(targetRot.Z);
            tWords[rotBase + 3] = FieldSchema.FloatToCanonicalBits(targetRot.W) ^ TxRotWMask;
        }

        TransformMath.PlaceSubtree(joint, nodes, hierarchy, hasParent ? parentMat : ReadOnlySpan<float>.Empty);
    }

    private static bool TryDecomposeLocalRotationWithScaleSigns(
        ReadOnlySpan<float> world,
        ReadOnlySpan<float> parent,
        float scaleX,
        float scaleY,
        float scaleZ,
        out Vector4 rotation)
    {
        double m00 = world[0], m01 = world[1], m02 = world[2];
        double m10 = world[4], m11 = world[5], m12 = world[6];
        double m20 = world[8], m21 = world[9], m22 = world[10];

        if (!parent.IsEmpty)
        {
            double a = parent[0], b = parent[1], c = parent[2];
            double e = parent[4], f = parent[5], g = parent[6];
            double h = parent[8], i = parent[9], j = parent[10];
            var dp = a * (f * j - g * i) - b * (e * j - g * h) + c * (e * i - f * h);
            if (!(Math.Abs(dp) >= 1e-12))
            {
                rotation = default;
                return false;
            }

            double inv00 = (f * j - g * i) / dp, inv01 = (c * i - b * j) / dp, inv02 = (b * g - c * f) / dp;
            double inv10 = (g * h - e * j) / dp, inv11 = (a * j - c * h) / dp, inv12 = (c * e - a * g) / dp;
            double inv20 = (e * i - f * h) / dp, inv21 = (b * h - a * i) / dp, inv22 = (a * f - b * e) / dp;

            double l00 = inv00 * m00 + inv01 * m10 + inv02 * m20;
            double l01 = inv00 * m01 + inv01 * m11 + inv02 * m21;
            double l02 = inv00 * m02 + inv01 * m12 + inv02 * m22;
            double l10 = inv10 * m00 + inv11 * m10 + inv12 * m20;
            double l11 = inv10 * m01 + inv11 * m11 + inv12 * m21;
            double l12 = inv10 * m02 + inv11 * m12 + inv12 * m22;
            double l20 = inv20 * m00 + inv21 * m10 + inv22 * m20;
            double l21 = inv20 * m01 + inv21 * m11 + inv22 * m21;
            double l22 = inv20 * m02 + inv21 * m12 + inv22 * m22;
            m00 = l00; m01 = l01; m02 = l02;
            m10 = l10; m11 = l11; m12 = l12;
            m20 = l20; m21 = l21; m22 = l22;
        }

        var d = m00 * (m11 * m22 - m12 * m21) - m01 * (m10 * m22 - m12 * m20) + m02 * (m10 * m21 - m11 * m20);
        if (!(Math.Abs(d) >= 1e-12))
        {
            rotation = default;
            return false;
        }

        var lenX = Math.Sqrt(m00 * m00 + m10 * m10 + m20 * m20);
        var lenY = Math.Sqrt(m01 * m01 + m11 * m11 + m21 * m21);
        var lenZ = Math.Sqrt(m02 * m02 + m12 * m12 + m22 * m22);
        if (!(lenX >= 1e-12 && lenY >= 1e-12 && lenZ >= 1e-12))
        {
            rotation = default;
            return false;
        }

        // Preserve existing local scale signs because ApplyWorldDeltaRotation leaves Transform.scale untouched.
        var sgnX = scaleX < 0f ? -1.0 : 1.0;
        var sgnY = scaleY < 0f ? -1.0 : 1.0;
        var sgnZ = scaleZ < 0f ? -1.0 : 1.0;
        if (d * sgnX * sgnY * sgnZ < 0.0) sgnX = -sgnX;

        var sx = lenX * sgnX;
        var sy = lenY * sgnY;
        var sz = lenZ * sgnZ;

        double r00 = m00 / sx, r10 = m10 / sx, r20 = m20 / sx;
        double r01 = m01 / sy, r11 = m11 / sy, r21 = m21 / sy;
        double r02 = m02 / sz, r12 = m12 / sz, r22 = m22 / sz;

        double qx, qy, qz, qw;
        var trace = r00 + r11 + r22;
        if (trace > 0.0)
        {
            var s = Math.Sqrt(trace + 1.0) * 2.0;
            qx = (r21 - r12) / s;
            qy = (r02 - r20) / s;
            qz = (r10 - r01) / s;
            qw = s * 0.25;
        }
        else if (r00 > r11 && r00 > r22)
        {
            var s = Math.Sqrt(1.0 + r00 - r11 - r22) * 2.0;
            qx = s * 0.25;
            qy = (r01 + r10) / s;
            qz = (r02 + r20) / s;
            qw = (r21 - r12) / s;
        }
        else if (r11 > r22)
        {
            var s = Math.Sqrt(1.0 + r11 - r00 - r22) * 2.0;
            qx = (r01 + r10) / s;
            qy = s * 0.25;
            qz = (r12 + r21) / s;
            qw = (r02 - r20) / s;
        }
        else
        {
            var s = Math.Sqrt(1.0 + r22 - r00 - r11) * 2.0;
            qx = (r02 + r20) / s;
            qy = (r12 + r21) / s;
            qz = s * 0.25;
            qw = (r10 - r01) / s;
        }

        var norm = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw) * (qw < 0.0 ? -1.0 : 1.0);
        if (!(Math.Abs(norm) >= 1e-12))
        {
            rotation = default;
            return false;
        }

        rotation = new Vector4((float)(qx / norm), (float)(qy / norm), (float)(qz / norm), (float)(qw / norm));
        return true;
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
            var pLoc = new RowLocation();

            ctx.Query("iks").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(TwoBoneIk, out var col)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var d = col.Get<TwoBoneIkData>(row);
                    if (!d.Enabled || !float.IsFinite(d.Weight) || d.Weight <= 0f || d.RootJoint.IsNone || d.MidJoint.IsNone || d.EndJoint.IsNone)
                        continue;
                    var depth = HierarchyDepth(d.RootJoint, parents, ref pLoc);
                    work.Add(new TwoBoneWork(depth, entities[row], d));
                }
            });

            if (work.Count == 0) return;
            work.Sort(static (a, b) =>
            {
                var cmp = a.Depth.CompareTo(b.Depth);
                return cmp != 0 ? cmp : a.Owner.Raw.CompareTo(b.Owner.Raw);
            });

            var nLoc = new RowLocation();
            var gLoc = new RowLocation();
            Span<float> curMat = stackalloc float[12];
            Span<float> rotMat = stackalloc float[12];
            Span<float> parentMat = stackalloc float[12];
            Span<float> origRot = stackalloc float[4];
            Span<float> targetRot = stackalloc float[4];
            Span<float> slerpOut = stackalloc float[4];

            for (var i = 0; i < work.Count; i++)
            {
                var d = work[i].Data;
                if (!float.IsFinite(d.Weight)) continue;
                var weight = Math.Clamp(d.Weight, 0f, 1f);
                if (weight <= 0f) continue;

                if (!TryGetWorldPosition(globals, d.RootJoint, ref gLoc, out var pRoot) ||
                    !TryGetWorldPosition(globals, d.MidJoint, ref gLoc, out var pMid) ||
                    !TryGetWorldPosition(globals, d.EndJoint, ref gLoc, out var pEnd))
                    continue;
                if (!IsFinite(in pRoot) || !IsFinite(in pMid) || !IsFinite(in pEnd))
                    continue;

                var target = !d.TargetEntity.IsNone && TryGetWorldPosition(globals, d.TargetEntity, ref gLoc, out var tEntPos)
                    ? tEntPos
                    : d.TargetPos;
                if (!IsFinite(in target)) continue;

                var pole = !d.PoleEntity.IsNone && TryGetWorldPosition(globals, d.PoleEntity, ref gLoc, out var pEntPos)
                    ? pEntPos
                    : d.PolePos;

                var vA = pMid - pRoot;
                var vB = pEnd - pMid;
                double lenA = vA.Length();
                double lenB = vB.Length();
                if (!double.IsFinite(lenA) || !double.IsFinite(lenB) || lenA < 1e-6 || lenB < 1e-6) continue;

                var curDirA = new Vector3((float)(vA.X / lenA), (float)(vA.Y / lenA), (float)(vA.Z / lenA));
                var vT = target - pRoot;
                double rawDist = vT.Length();
                if (!double.IsFinite(rawDist)) continue;
                var dirT = rawDist > 1e-6
                    ? new Vector3((float)(vT.X / rawDist), (float)(vT.Y / rawDist), (float)(vT.Z / rawDist))
                    : curDirA;

                var minDist = Math.Abs(lenA - lenB) + 1e-5;
                var maxDist = (lenA + lenB) - 1e-5;
                if (minDist > maxDist) minDist = maxDist = lenA + lenB;
                var clampedDist = Math.Clamp(rawDist, minDist, maxDist);

                // Resolve bend plane perpendicular to dirT oriented toward pole vector; fall back cleanly on non-finite pole.
                Vector3 bendDir;
                var hasPole = false;
                if (IsFinite(in pole))
                {
                    var vPole = pole - pRoot;
                    var polePerp = vPole - Vector3.Dot(vPole, dirT) * dirT;
                    var polePerpSq = polePerp.LengthSquared();
                    if (float.IsFinite(polePerpSq) && polePerpSq > 1e-10f)
                    {
                        bendDir = Vector3.Normalize(polePerp);
                        hasPole = true;
                    }
                    else
                    {
                        bendDir = default;
                    }
                }
                else
                {
                    bendDir = default;
                }
                if (!hasPole)
                {
                    var curPerp = vA - Vector3.Dot(vA, dirT) * dirT;
                    var curPerpSq = curPerp.LengthSquared();
                    bendDir = float.IsFinite(curPerpSq) && curPerpSq > 1e-10f
                        ? Vector3.Normalize(curPerp)
                        : DeterministicOrthogonal(dirT);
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
                    nodes, globals, parents, hier,
                    ref nLoc, ref gLoc, ref pLoc,
                    curMat, rotMat, parentMat, origRot, targetRot, slerpOut);

                if (!TryGetWorldPosition(globals, d.MidJoint, ref gLoc, out var updatedMid) ||
                    !TryGetWorldPosition(globals, d.EndJoint, ref gLoc, out var updatedEnd))
                    continue;

                var curVecB = updatedEnd - updatedMid;
                if (curVecB.LengthSquared() < 1e-12f) continue;
                var curDirB = Vector3.Normalize(curVecB);

                var qMidDelta = FromToRotation(curDirB, desiredDirB, planeNormal);
                ApplyWorldDeltaRotation(
                    d.MidJoint, in qMidDelta, weight,
                    nodes, globals, parents, hier,
                    ref nLoc, ref gLoc, ref pLoc,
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
            var pLoc = new RowLocation();

            ctx.Query("iks").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(FabrikIk, out var col)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var d = col.Get<FabrikIkData>(row);
                    if (!d.Enabled || !float.IsFinite(d.Weight) || d.Weight <= 0f || d.EndJoint.IsNone) continue;
                    var bones = Math.Clamp((int)d.ChainLength, MinFabrikChainLength, MaxFabrikChainLength);
                    var chainRoot = d.EndJoint;
                    for (var b = 0; b < bones; b++)
                    {
                        var p = ParentOf(chainRoot, parents, ref pLoc);
                        if (!p.HasValue) break;
                        chainRoot = p.Value;
                    }
                    var depth = HierarchyDepth(chainRoot, parents, ref pLoc);
                    work.Add(new FabrikWork(depth, entities[row], d));
                }
            });

            if (work.Count == 0) return;
            work.Sort(static (a, b) =>
            {
                var cmp = a.Depth.CompareTo(b.Depth);
                return cmp != 0 ? cmp : a.Owner.Raw.CompareTo(b.Owner.Raw);
            });

            var nLoc = new RowLocation();
            var gLoc = new RowLocation();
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
                var d = work[wi].Data;
                if (!float.IsFinite(d.Weight)) continue;
                var weight = Math.Clamp(d.Weight, 0f, 1f);
                if (weight <= 0f) continue;

                var wantBones = Math.Clamp((int)d.ChainLength, MinFabrikChainLength, MaxFabrikChainLength);
                var revCount = 0;
                var cur = d.EndJoint;
                while (revCount <= wantBones)
                {
                    if (!TryGetWorldPosition(globals, cur, ref gLoc, out _)) break;
                    chain[revCount++] = cur;
                    if (revCount > wantBones) break;
                    var p = ParentOf(cur, parents, ref pLoc);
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
                    if (!TryGetWorldPosition(globals, chain[j], ref gLoc, out pos[j]) || !IsFinite(in pos[j]))
                    {
                        valid = false;
                        break;
                    }
                }
                if (!valid) continue;

                var totalLength = 0f;
                for (var b = 0; b < boneCount; b++)
                {
                    var len = Vector3.Distance(pos[b], pos[b + 1]);
                    if (!float.IsFinite(len) || len < 1e-6f) { valid = false; break; }
                    lengths[b] = len;
                    totalLength += len;
                }
                if (!valid || !float.IsFinite(totalLength)) continue;

                var target = !d.TargetEntity.IsNone && TryGetWorldPosition(globals, d.TargetEntity, ref gLoc, out var tEntPos)
                    ? tEntPos
                    : d.TargetPos;
                if (!IsFinite(in target)) continue;
                var rootOrigin = pos[0];
                var toTarget = target - rootOrigin;
                var distToTarget = toTarget.Length();
                if (!float.IsFinite(distToTarget)) continue;
                var fallbackDir = boneCount > 0 ? Vector3.Normalize(pos[1] - pos[0]) : Vector3.UnitY;

                if (distToTarget >= totalLength)
                {
                    var dir = distToTarget > 1e-6f ? toTarget / distToTarget : fallbackDir;
                    for (var b = 0; b < boneCount; b++)
                        pos[b + 1] = pos[b] + dir * lengths[b];
                }
                else
                {
                    var tol = float.IsFinite(d.Tolerance) ? Math.Clamp(d.Tolerance, 0.0001f, 1f) : 0.001f;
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
                    if (!TryGetWorldPosition(globals, chain[b], ref gLoc, out var curA) ||
                        !TryGetWorldPosition(globals, chain[b + 1], ref gLoc, out var curB))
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
                        nodes, globals, parents, hier,
                        ref nLoc, ref gLoc, ref pLoc,
                        curMat, rotMat, parentMat, origRot, targetRot, slerpOut);
                }
            }
        });

    private static bool IsFinite(in Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
