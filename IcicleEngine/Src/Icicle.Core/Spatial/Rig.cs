using System.Runtime.CompilerServices;
namespace Icicle.Core;

[IcicleComponent("icicle.Skeleton")]
public partial struct Skeleton;

[IcicleComponent("icicle.Joint", Requires = [typeof(Transform)])]
public partial struct Joint
{
    public Entity Skeleton;
    public uint Index;
}

[IcicleComponent("icicle.SkinnedMesh")]
public partial struct SkinnedMesh
{
    public Entity Skeleton;
}

[InlineArray(RigComponents.MaxMorphWeights)]
public struct MorphWeightValues
{
    private float _first;
}

[IcicleComponent("icicle.MorphWeights")]
public partial struct MorphWeights
{
    [IcicleField(Animatable = true)]
    public MorphWeightValues Weights;
}

[IcicleComponent("icicle.AnimationTarget")]
public partial struct AnimationTarget
{
    public Entity Player = Entity.None;
    public uint Id;
}

/// <summary>
/// What a Model brings with its geometry: Skeletons, skinning, morph weights and the ids Animation Clips find Entities by.
/// A Model with them loads and draws in an App that plays no Animation.
/// </summary>
public static class RigComponents
{
    public const int MaxMorphWeights = 128;

    public static ComponentDefinition<Skeleton> Skeleton => global::Icicle.Core.Skeleton.Definition;

    public static ComponentDefinition<Joint> Joint => global::Icicle.Core.Joint.Definition;

    public static ComponentDefinition<SkinnedMesh> SkinnedMesh => global::Icicle.Core.SkinnedMesh.Definition;

    public static ComponentDefinition<MorphWeights> MorphWeights => global::Icicle.Core.MorphWeights.Definition;

    public static ComponentDefinition<AnimationTarget> AnimationTarget => global::Icicle.Core.AnimationTarget.Definition;
}

/// <summary>Registers <see cref="RigComponents"/>.</summary>
public static class RigPlugin
{
    public static PluginDefinition Instance { get; } = new(
        "icicle.rig",
        requires: [TransformPlugin.Instance],
        register:
        [
            RigComponents.Skeleton,
            RigComponents.Joint,
            RigComponents.SkinnedMesh,
            RigComponents.MorphWeights,
            RigComponents.AnimationTarget,
        ]);
}
