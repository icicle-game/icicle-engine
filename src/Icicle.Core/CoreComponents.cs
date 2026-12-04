using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>Read-only view over the World's parent-child hierarchy, safe for concurrent reads.</summary>
public interface IHierarchy
{
    IReadOnlyList<Entity> Children(Entity parent);
    bool HasChildren(Entity parent);
    void ForEachChild(Entity parent, Action<Entity> visitor);
}

/// <summary>Core built-in Component definitions shared across engine subsystems.</summary>
public static class CoreComponents
{
    /// <summary>Makes an Entity a child of <c>parent</c>; mutate via Spawn/Insert/Remove.</summary>
    public static ComponentDefinition ChildOf { get; } = ComponentDefinition.Define(
        "icicle.ChildOf",
        ComponentSchema.Create(("parent", FieldSchema.EntityRef)),
        track: true);

    /// <summary>Optional stable string identifier assigned to an Entity in a Scene.</summary>
    public static ComponentDefinition SceneId { get; } = ComponentDefinition.DefineObject<string>(
        "icicle.SceneId",
        serializer: new ValueSerializer<string>(
            s => JsonValue.Create(s),
            j => j?.GetValue<string>() ?? string.Empty));

    /// <summary>World-space row-major 3x4 affine transform derived along the Hierarchy.</summary>
    public static ComponentDefinition GlobalTransform { get; } = ComponentDefinition.Define(
        "icicle.GlobalTransform",
        ComponentSchema.Create(("matrix", FieldSchema.Mat3x4f)),
        derived: true);

    /// <summary>Local translation (m), unit quaternion rotation [x,y,z,w], and scale relative to parent.</summary>
    public static ComponentDefinition Transform { get; } = ComponentDefinition.Define(
        "icicle.Transform",
        ComponentSchema.Create(
            ("translation", FieldSchema.Vec3f.Animatable().Unit("m").Label("Position")),
            ("rotation", FieldSchema.Vec4f.Default(new[] { 0f, 0f, 0f, 1f }).Animatable(asRotation: true)),
            ("scale", FieldSchema.Vec3f.Default(new[] { 1f, 1f, 1f }).Animatable())),
        requires: [GlobalTransform]);
}
