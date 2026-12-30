using System.Numerics;
using Icicle.Animation;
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
    private const string Name = "FootIk";

    private static readonly ComponentSchema FootIkSchema = ComponentSchema.Create(
        ("rayOriginOffset", FieldSchema.F32.Default(0.5f).Bounds(min: 0)),
        ("rayDistance", FieldSchema.F32.Default(1.2f).Bounds(min: 0.01)),
        ("footHeightOffset", FieldSchema.F32.Default(0.05f).Bounds(min: 0)),
        ("layerMask", FieldSchema.U32.Default(PhysicsConstants.AllLayers)),
        ("maxWeight", FieldSchema.F32.Default(1f).Bounds(min: 0, max: 1).Slider(0, 1)),
        ("enabled", FieldSchema.Bool.Default(true)));

    private static readonly ColumnField<float> RayOriginOffset = FootIkSchema.Column<float>("rayOriginOffset");
    private static readonly ColumnField<float> RayDistance = FootIkSchema.Column<float>("rayDistance");
    private static readonly ColumnField<float> FootHeightOffset = FootIkSchema.Column<float>("footHeightOffset");
    private static readonly ColumnField<uint> LayerMask = FootIkSchema.Column<uint>("layerMask");
    private static readonly ColumnField<float> MaxWeight = FootIkSchema.Column<float>("maxWeight");
    private static readonly ColumnField<bool> Enabled = FootIkSchema.Column<bool>("enabled");

    [ThreadStatic]
    private static List<Entity>? t_exclude;

    public static ComponentDefinition<FootIkData> Component { get; } = ComponentDefinition.Define(
        "icicle.FootIk",
        FootIkSchema,
        requires: [AnimationComponents.TwoBoneIk],
        readRow: static (words, row) => new FootIkData(
            RayOriginOffset.Read(words, row),
            RayDistance.Read(words, row),
            FootHeightOffset.Read(words, row),
            LayerMask.Read(words, row),
            MaxWeight.Read(words, row),
            Enabled.Read(words, row)),
        writeRow: static (Span<uint> words, int row, in FootIkData v) =>
        {
            RayOriginOffset.Write(words, row, v.RayOriginOffset);
            RayDistance.Write(words, row, v.RayDistance);
            FootHeightOffset.Write(words, row, v.FootHeightOffset);
            LayerMask.Write(words, row, v.LayerMask);
            MaxWeight.Write(words, row, v.MaxWeight);
            Enabled.Write(words, row, v.Enabled);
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
                    JointPose.RequireFinite(Name, entities[row], "rayOriginOffset", foot.RayOriginOffset);
                    JointPose.RequireFinite(Name, entities[row], "rayDistance", foot.RayDistance);
                    JointPose.RequireFinite(Name, entities[row], "footHeightOffset", foot.FootHeightOffset);
                    JointPose.RequireFinite(Name, entities[row], "maxWeight", foot.MaxWeight);

                    var ik = ikCol.Get<TwoBoneIkData>(row);
                    if (!JointPose.TryGetWorldPosition(globals, ik.EndJoint, out var footPos) || foot.MaxWeight <= 0f)
                    {
                        var cleared = ik with { Weight = 0f };
                        ikCol.Set(row, in cleared);
                        continue;
                    }
                    JointPose.RequireFinite(Name, entities[row], "endJoint position", footPos);

                    var origin = footPos + Vector3.UnitY * MathF.Max(0f, foot.RayOriginOffset);
                    var maxDist = MathF.Max(0.01f, foot.RayDistance);
                    exclude.Clear();
                    AddWithAncestors(exclude, entities[row], parents);
                    AddWithAncestors(exclude, ik.RootJoint, parents);
                    AddWithAncestors(exclude, ik.MidJoint, parents);
                    AddWithAncestors(exclude, ik.EndJoint, parents);
                    var filter = new PhysicsQueryFilter(foot.LayerMask, exclude, IncludeSensors: false);
                    var hit = queries.Raycast(origin, -Vector3.UnitY, maxDist, filter);

                    if (hit.HasValue)
                    {
                        JointPose.RequireFinite(Name, entities[row], "raycast hit point", hit.Value.Point);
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

    private static void AddWithAncestors(List<Entity> exclude, Entity start, Query parents)
    {
        var cur = start;
        for (var depth = 0; depth < 64 && !cur.IsNone; depth++)
        {
            if (exclude.Contains(cur)) break;
            exclude.Add(cur);
            if (JointPose.ParentOf(parents, cur) is not { } parent) break;
            cur = parent;
        }
    }

    /// <summary>Plants the feet of an App that has both Physics and Animation.</summary>
    public static PluginDefinition Plugin { get; } = new(
        "icicle.footIk",
        requires: [PhysicsPlugin.Instance, AnimationPlugin.Instance],
        register: [Component, System]);
}
