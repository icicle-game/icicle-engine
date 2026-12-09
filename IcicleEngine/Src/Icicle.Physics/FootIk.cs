using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Strongly-typed POD <c>icicle.FootIk</c> row value.</summary>
public readonly record struct FootIkData(
    float RayOriginOffset,
    float RayDistance,
    float FootHeightOffset,
    uint LayerMask,
    float MaxWeight,
    bool Enabled)
{
    public static FootIkData Default => new(0.5f, 1.2f, 0.05f, PhysicsConstants.AllLayers, 1f, true);
}

/// <summary>
/// Raycast-driven ground-planting Pose Modifier (<c>icicle.FootIk</c>) writing
/// <see cref="AnimationComponents.TwoBoneIk"/> targets inside <see cref="TransformPlugin.PoseSetId"/>.
/// </summary>
public static class FootIk
{
    public const string SystemId = "icicle.physics.footIk";

    private static readonly ComponentSchema FootIkSchema = ComponentSchema.Create(
        ("rayOriginOffset", FieldSchema.F32.Default(0.5f).Bounds(min: 0)),
        ("rayDistance", FieldSchema.F32.Default(1.2f).Bounds(min: 0.01)),
        ("footHeightOffset", FieldSchema.F32.Default(0.05f).Bounds(min: 0)),
        ("layerMask", FieldSchema.U32.Default(PhysicsConstants.AllLayers)),
        ("maxWeight", FieldSchema.F32.Default(1f).Bounds(min: 0, max: 1).Slider(0, 1)),
        ("enabled", FieldSchema.Bool.Default(true)));

    private static readonly int RayOriginOff = FootIkSchema.GetField("rayOriginOffset").WordOffset;
    private static readonly uint RayOriginMask = FootIkSchema.GetField("rayOriginOffset").Field.Mask![0];
    private static readonly int RayDistOff = FootIkSchema.GetField("rayDistance").WordOffset;
    private static readonly uint RayDistMask = FootIkSchema.GetField("rayDistance").Field.Mask![0];
    private static readonly int FootHeightOff = FootIkSchema.GetField("footHeightOffset").WordOffset;
    private static readonly uint FootHeightMask = FootIkSchema.GetField("footHeightOffset").Field.Mask![0];
    private static readonly int LayerMaskOff = FootIkSchema.GetField("layerMask").WordOffset;
    private static readonly uint LayerMaskMask = FootIkSchema.GetField("layerMask").Field.Mask![0];
    private static readonly int MaxWeightOff = FootIkSchema.GetField("maxWeight").WordOffset;
    private static readonly uint MaxWeightMask = FootIkSchema.GetField("maxWeight").Field.Mask![0];
    private static readonly int EnabledOff = FootIkSchema.GetField("enabled").WordOffset;
    private static readonly uint EnabledMask = FootIkSchema.GetField("enabled").Field.Mask![0];

    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;
    private static readonly int ChildOfParentOff = CoreComponents.ChildOf.Schema.GetField("parent").WordOffset;

    [ThreadStatic]
    private static List<Entity>? t_exclude;

    public static ComponentDefinition<FootIkData> Component { get; } = ComponentDefinition.Define(
        "icicle.FootIk",
        FootIkSchema,
        requires: [AnimationComponents.TwoBoneIk],
        readRow: static (words, baseWord) => new FootIkData(
            BitConverter.UInt32BitsToSingle(words[baseWord + RayOriginOff] ^ RayOriginMask),
            BitConverter.UInt32BitsToSingle(words[baseWord + RayDistOff] ^ RayDistMask),
            BitConverter.UInt32BitsToSingle(words[baseWord + FootHeightOff] ^ FootHeightMask),
            words[baseWord + LayerMaskOff] ^ LayerMaskMask,
            BitConverter.UInt32BitsToSingle(words[baseWord + MaxWeightOff] ^ MaxWeightMask),
            (words[baseWord + EnabledOff] ^ EnabledMask) != 0u),
        writeRow: static (Span<uint> words, int baseWord, in FootIkData v) =>
        {
            words[baseWord + RayOriginOff] = FieldSchema.FloatToCanonicalBits(v.RayOriginOffset) ^ RayOriginMask;
            words[baseWord + RayDistOff] = FieldSchema.FloatToCanonicalBits(v.RayDistance) ^ RayDistMask;
            words[baseWord + FootHeightOff] = FieldSchema.FloatToCanonicalBits(v.FootHeightOffset) ^ FootHeightMask;
            words[baseWord + LayerMaskOff] = v.LayerMask ^ LayerMaskMask;
            words[baseWord + MaxWeightOff] = FieldSchema.FloatToCanonicalBits(v.MaxWeight) ^ MaxWeightMask;
            words[baseWord + EnabledOff] = (v.Enabled ? 1u : 0u) ^ EnabledMask;
        });

    public static SystemDefinition System { get; } = SystemDefinition.Define(
        SystemId,
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.PoseSetId],
        before: [AnimationPlugin.TwoBoneIkSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["feet"] = SystemParam.Query([QueryTerm.Read(Component), QueryTerm.Write(AnimationComponents.TwoBoneIk)]),
            ["globals"] = SystemParam.Query([QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["queries"] = SystemParam.Res(PhysicsResources.Queries),
        },
        run: static ctx =>
        {
            if (!ctx.TryResource<IPhysicsQueries>("queries", out var queries)) return;
            var globals = ctx.Query("globals");
            var parents = ctx.Query("parents");
            var gLoc = new RowLocation();
            var pLoc = new RowLocation();
            var exclude = t_exclude ??= new List<Entity>(16);

            ctx.Query("feet").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Component, out var footCol) ||
                    !chunk.TryGetColumn(AnimationComponents.TwoBoneIk, out var ikCol))
                    return;

                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var foot = footCol.Get<FootIkData>(row);
                    if (!foot.Enabled) continue;

                    var ik = ikCol.Get<TwoBoneIkData>(row);
                    if (ik.EndJoint.IsNone ||
                        !globals.Locate(ik.EndJoint, ref gLoc) ||
                        gLoc.Chunk is null ||
                        !gLoc.Chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol))
                    {
                        var cleared = ik with { Weight = 0f };
                        ikCol.Set(row, in cleared);
                        continue;
                    }

                    var b = gLoc.Row * gCol.StrideWords + GtMatrixOff;
                    var m = gCol.Floats;
                    var footPos = new Vector3(m[b + 3], m[b + 7], m[b + 11]);

                    if (!IsFinite(in footPos) ||
                        !float.IsFinite(foot.RayOriginOffset) ||
                        !float.IsFinite(foot.RayDistance) ||
                        !float.IsFinite(foot.FootHeightOffset) ||
                        !float.IsFinite(foot.MaxWeight) ||
                        foot.MaxWeight <= 0f)
                    {
                        var invalid = ik with { Weight = 0f };
                        ikCol.Set(row, in invalid);
                        continue;
                    }

                    var origin = footPos + Vector3.UnitY * MathF.Max(0f, foot.RayOriginOffset);
                    var maxDist = MathF.Max(0.01f, foot.RayDistance);
                    exclude.Clear();
                    AddWithAncestors(exclude, entities[row], parents, ref pLoc);
                    AddWithAncestors(exclude, ik.RootJoint, parents, ref pLoc);
                    AddWithAncestors(exclude, ik.MidJoint, parents, ref pLoc);
                    AddWithAncestors(exclude, ik.EndJoint, parents, ref pLoc);
                    var filter = new PhysicsQueryFilter(foot.LayerMask, exclude, IncludeSensors: false);
                    var hit = queries.Raycast(origin, -Vector3.UnitY, maxDist, filter);

                    if (hit.HasValue && IsFinite(hit.Value.Point))
                    {
                        var targetPos = hit.Value.Point + Vector3.UnitY * MathF.Max(0f, foot.FootHeightOffset);
                        var updated = ik with
                        {
                            TargetEntity = Entity.None,
                            TargetPos = targetPos,
                            Weight = Math.Clamp(foot.MaxWeight, 0f, 1f),
                        };
                        ikCol.Set(row, in updated);
                    }
                    else
                    {
                        var missed = ik with { Weight = 0f };
                        ikCol.Set(row, in missed);
                    }
                }
            });
        });

    private static void AddWithAncestors(List<Entity> exclude, Entity start, Query parents, ref RowLocation pLoc)
    {
        var cur = start;
        for (var depth = 0; depth < 64 && !cur.IsNone; depth++)
        {
            if (exclude.Contains(cur)) break;
            exclude.Add(cur);
            if (!parents.Locate(cur, ref pLoc) ||
                pLoc.Chunk is null ||
                !pLoc.Chunk.TryGetColumn(CoreComponents.ChildOf, out var col))
                break;
            var off = pLoc.Row * col.StrideWords + ChildOfParentOff;
            var words = col.Words;
            cur = new Entity(words[off] | ((ulong)words[off + 1] << 32));
        }
    }

    private static bool IsFinite(in Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
