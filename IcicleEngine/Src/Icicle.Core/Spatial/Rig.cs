using System.Runtime.CompilerServices;
namespace Icicle.Core;

/// <summary>Marks the Entity that stands for a whole set of Joints: each <see cref="Joint"/> and each <see cref="SkinnedMesh"/> that belong together name it.</summary>
[IcicleComponent("icicle.Skeleton", Icon = "skeleton", IconRank = 12)]
public partial struct Skeleton;

/// <summary>One bone of a Model: its Transform moves the vertices of a <see cref="SkinnedMesh"/> that are bound to it.</summary>
[IcicleComponent("icicle.Joint", Icon = "joint", Requires = [typeof(Transform)])]
public partial struct Joint
{
    /// <summary>The Entity with the <c>Skeleton</c> that it belongs to.</summary>
    public Entity Skeleton;
    /// <summary>Number by which the vertices of the Mesh name this Joint. The importer writes it.</summary>
    public uint Index;
}

/// <summary>Draws the Mesh of this Entity bent by the Joints of a Skeleton, which also place it: its own Transform does not move it.</summary>
[IcicleComponent("icicle.SkinnedMesh", Icon = "mesh", IconRank = 10)]
public partial struct SkinnedMesh
{
    /// <summary>The Entity with the <c>Skeleton</c> whose Joints bend the Mesh.</summary>
    public Entity Skeleton;
}

[InlineArray(RigComponents.MaxMorphWeights)]
public struct MorphWeightValues
{
    private float _first;
}

/// <summary>How far the Mesh of this Entity is changed towards its morph targets, such as the expressions of a face.</summary>
[IcicleComponent("icicle.MorphWeights", Icon = "avatar")]
public partial struct MorphWeights
{
    /// <summary>Share of each morph target, in the order of the Mesh: 0 leaves it out, 1 applies it in full.</summary>
    [IcicleField(Animatable = true)]
    public MorphWeightValues Weights;
}

/// <summary>Lets Animation Clips move this Entity: a Clip finds it by <see cref="Id"/> under its <c>AnimationPlayer</c>.</summary>
[IcicleComponent("icicle.AnimationTarget", Icon = "animation")]
public partial struct AnimationTarget
{
    /// <summary>The Entity with the <c>AnimationPlayer</c> that moves this one. When empty, the engine writes the nearest one here, from the Entity itself upwards.</summary>
    public Entity Player = Entity.None;
    /// <summary>Hash of the name path by which Clips name this Entity. The importer writes it.</summary>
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
