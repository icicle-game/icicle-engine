using System.Numerics;
using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Plants a foot on the ground below it: finds the ground with a ray and aims the leg's <see cref="TwoBoneIk"/> there.</summary>
[IcicleComponent("icicle.FootIk", Icon = "skeleton", Requires = [typeof(TwoBoneIk)])]
public partial struct FootIk
{
    /// <summary>How far above the animated foot the ray starts, so that it also finds ground higher than the foot.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float RayOriginOffset = 0.5f;

    /// <summary>Length of the ray down from its start. Ground further below leaves the foot to the animation.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float RayDistance = 1.2f;

    /// <summary>Height at which the foot Joint is held above the ground, such as that of the ankle.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float FootHeightOffset = 0.05f;

    /// <summary>Bits of the Layers of the Colliders that count as ground. Sensors and the character itself never do.</summary>
    public uint LayerMask = PhysicsConstants.AllLayers;

    /// <summary>How far the leg follows the ground while there is some, given to the <see cref="TwoBoneIk"/> as its weight; 0 leaves the leg to the animation.</summary>
    [IcicleField(Min = 0, Max = 1, Slider = [0, 1])]
    public float MaxWeight = 1f;

    /// <summary>Whether the foot follows the ground. Off, the weight of the <see cref="TwoBoneIk"/> is 0 and the leg is left to the animation.</summary>
    public bool Enabled = true;
}

/// <summary>
/// Raycast-driven ground-planting Pose Modifier (<c>icicle.FootIk</c>) writing
/// <see cref="AnimationComponents.TwoBoneIk"/> targets inside <see cref="TransformPlugin.PoseSetId"/>.
/// </summary>
public static class FootIkPlugin
{
    public const string SystemId = "icicle.physics.footIk";
    private const string Name = "FootIk";

    [ThreadStatic]
    private static List<Entity>? t_exclude;

    public static SystemDefinition System { get; } = SystemDefinition.Define(
        SystemId,
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.PoseSetId],
        before: [AnimationPlugin.TwoBoneIkSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["feet"] = SystemParam.Query([QueryTerm.Read(FootIk.Definition), QueryTerm.Write(AnimationComponents.TwoBoneIk)]),
            ["globals"] = SystemParam.Query([QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["queries"] = SystemParam.Res(PhysicsResources.Queries),
        },
        run: static ctx =>
        {
            if (!ctx.TryResource<PhysicsQueries>("queries", out var queries)) return;
            var globals = ctx.Query("globals");
            var parents = ctx.Query("parents");
            var exclude = t_exclude ??= new List<Entity>(16);

            ctx.Query("feet").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(FootIk.Definition, out var footCol) ||
                    !chunk.TryGetColumn(AnimationComponents.TwoBoneIk, out var ikCol))
                    return;

                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var foot = footCol.Get<FootIk>(row);
                    if (!foot.Enabled)
                    {
                        var free = ikCol.Get<TwoBoneIk>(row) with { Weight = 0f };
                        ikCol.Set(row, in free);
                        continue;
                    }
                    JointPose.RequireFinite(Name, entities[row], "rayOriginOffset", foot.RayOriginOffset);
                    JointPose.RequireFinite(Name, entities[row], "rayDistance", foot.RayDistance);
                    JointPose.RequireFinite(Name, entities[row], "footHeightOffset", foot.FootHeightOffset);
                    JointPose.RequireFinite(Name, entities[row], "maxWeight", foot.MaxWeight);

                    var ik = ikCol.Get<TwoBoneIk>(row);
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
        icon: "skeleton",
        requires: [PhysicsPlugin.Instance, AnimationPlugin.Instance],
        register: [PhysicsComponents.FootIk, System]);
}
