namespace Icicle.Core;

/// <summary>
/// What a Model brings with its geometry: Skeletons, skinning, morph weights and the ids Animation Clips find Entities by.
/// A Model with them loads and draws in an App that plays no Animation.
/// </summary>
public static class RigComponents
{
    public const int MaxMorphWeights = 128;

    public static ComponentDefinition Skeleton { get; } = ComponentDefinition.DefineTag("icicle.Skeleton");

    public static ComponentDefinition Joint { get; } = ComponentDefinition.Define(
        "icicle.Joint",
        ComponentSchema.Create(
            ("skeleton", FieldSchema.EntityRef),
            ("index", FieldSchema.U32)),
        requires: [CoreComponents.Transform]);

    public static ComponentDefinition SkinnedMesh { get; } = ComponentDefinition.Define(
        "icicle.SkinnedMesh",
        ComponentSchema.Create(("skeleton", FieldSchema.EntityRef)));

    public static ComponentDefinition MorphWeights { get; } = ComponentDefinition.Define(
        "icicle.MorphWeights",
        ComponentSchema.Create(
            ("weights", FieldSchema.Array(FieldSchema.F32, MaxMorphWeights).Animatable())));

    public static ComponentDefinition AnimationTarget { get; } = ComponentDefinition.Define(
        "icicle.AnimationTarget",
        ComponentSchema.Create(
            ("player", FieldSchema.EntityRef.Default(Entity.None)),
            ("id", FieldSchema.U32)));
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
