using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>Read-only view over the World's parent-child hierarchy, safe for concurrent reads.</summary>
public abstract class Hierarchy : ISystemParam<Hierarchy>
{
    static SystemParam? ISystemParam<Hierarchy>.Declare() => SystemParam.Hierarchy();
    static Hierarchy ISystemParam<Hierarchy>.Bind(SystemContext context, string name) => context.Hierarchy;

    public abstract IReadOnlyList<Entity> Children(Entity parent);
    public abstract bool HasChildren(Entity parent);
    public abstract void ForEachChild(Entity parent, Action<Entity> visitor);

    /// <summary>The first child of <paramref name="parent"/>; with <see cref="NextSibling"/>, a walk that allocates nothing.</summary>
    public abstract Entity? FirstChild(Entity parent);
    public abstract Entity? NextSibling(Entity entity);
}

/// <summary>Makes an Entity a child of <see cref="Parent"/>: it moves with it, and despawns with it. Spawn or insert it to attach, remove it to detach.</summary>
[IcicleComponent("icicle.ChildOf", Icon = "hierarchy", Track = true)]
public partial struct ChildOf
{
    /// <summary>The Entity it belongs to.</summary>
    public Entity Parent;

    public ChildOf(Entity parent) => Parent = parent;
}

/// <summary>Where an Entity is, how it is turned and how large it is, relative to its parent.</summary>
[IcicleComponent("icicle.Transform", Icon = "transform", Requires = [typeof(GlobalTransform)])]
public partial record struct Transform
{
    /// <summary>Position relative to the parent, or in the world without one.</summary>
    [IcicleField(Animatable = true, Unit = "m", Label = "Position")]
    public Vector3 Translation;

    /// <summary>Rotation relative to the parent, or in the world without one, as a unit quaternion in the order X, Y, Z, W.</summary>
    [IcicleField(Rotation = true)]
    public Quaternion Rotation = Quaternion.Identity;

    /// <summary>Size factor along each of its own axes, which its children take over; a negative value mirrors.</summary>
    [IcicleField(Animatable = true)]
    public Vector3 Scale = Vector3.One;

    public Transform(Vector3 translation) => Translation = translation;

    public Transform(Vector3 translation, Quaternion rotation) : this(translation) => Rotation = rotation;

    public Transform(Vector3 translation, Quaternion rotation, Vector3 scale) => (Translation, Rotation, Scale) = (translation, rotation, scale);
}

/// <summary>Where an Entity is in the world, which the engine works out from its <see cref="Transform"/> and its parents. Each row is one axis of the world, with the translation in W.</summary>
public record struct GlobalTransform : IComponent<GlobalTransform>
{
    public Vector4 X;
    public Vector4 Y;
    public Vector4 Z;

    public static ComponentDefinition<GlobalTransform> Definition { get; } = ComponentDefinition.Define<GlobalTransform>(
        "icicle.GlobalTransform",
        ComponentSchema.Create(("matrix", FieldSchema.Mat3x4f.Describe(ComponentSchema.KeepsDescriptions ? "Three rows, one for each axis of the world: the turned and scaled axes of the Entity, then its position." : null)))
            .Describe(ComponentSchema.KeepsDescriptions ? "Where an Entity is in the world. The engine works it out from the Transform and the parents of the Entity." : null),
        derived: true);

    /// <summary>The position in the world, in meters.</summary>
    public readonly Vector3 Translation => new(X.W, Y.W, Z.W);

    public static GlobalTransform ReadRow(ReadOnlySpan<uint> words, int baseWord) => MemoryMarshal.Read<GlobalTransform>(MemoryMarshal.AsBytes(words[baseWord..]));
    public static void WriteRow(Span<uint> words, int baseWord, in GlobalTransform value) => MemoryMarshal.Write(MemoryMarshal.AsBytes(words[baseWord..]), in value);
}

/// <summary>Core built-in Component definitions shared across engine subsystems.</summary>
public static class CoreComponents
{
    public static ComponentDefinition<ChildOf> ChildOf => global::Icicle.Core.ChildOf.Definition;

    /// <summary>Optional stable string identifier assigned to an Entity in a Scene.</summary>
    public static ComponentDefinition SceneId { get; } = ComponentDefinition.DefineObject<string>(
        "icicle.SceneId",
        serializer: new ValueSerializer<string>(
            s => JsonValue.Create(s),
            j => j?.GetValue<string>() ?? string.Empty));

    public static ComponentDefinition<GlobalTransform> GlobalTransform => global::Icicle.Core.GlobalTransform.Definition;

    public static ComponentDefinition<Transform> Transform => global::Icicle.Core.Transform.Definition;
}
