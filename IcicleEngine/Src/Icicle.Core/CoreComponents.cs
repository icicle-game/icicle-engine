using System.Numerics;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>Read-only view over the World's parent-child hierarchy, safe for concurrent reads.</summary>
public interface IHierarchy
{
    IReadOnlyList<Entity> Children(Entity parent);
    bool HasChildren(Entity parent);
    void ForEachChild(Entity parent, Action<Entity> visitor);

    /// <summary>The first child of <paramref name="parent"/>; with <see cref="NextSibling"/>, a walk that allocates nothing.</summary>
    Entity? FirstChild(Entity parent);
    Entity? NextSibling(Entity entity);
}

/// <summary>Core built-in Component definitions shared across engine subsystems.</summary>
public static class CoreComponents
{
    private static readonly ComponentSchema TransformSchema = ComponentSchema.Create(
        ("translation", FieldSchema.Vec3f.Animatable().Unit("m").Label("Position")),
        ("rotation", FieldSchema.Vec4f.Default(new[] { 0f, 0f, 0f, 1f }).Animatable(asRotation: true)),
        ("scale", FieldSchema.Vec3f.Default(new[] { 1f, 1f, 1f }).Animatable()));

    private static readonly int TxTransOff = TransformSchema.GetField("translation").WordOffset;
    private static readonly int TxRotOff = TransformSchema.GetField("rotation").WordOffset;
    private static readonly int TxScaleOff = TransformSchema.GetField("scale").WordOffset;
    private static readonly uint TxRotWMask = TransformSchema.GetField("rotation").Field.Mask![3];
    private static readonly uint TxScaleXMask = TransformSchema.GetField("scale").Field.Mask![0];
    private static readonly uint TxScaleYMask = TransformSchema.GetField("scale").Field.Mask![1];
    private static readonly uint TxScaleZMask = TransformSchema.GetField("scale").Field.Mask![2];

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
    public static ComponentDefinition<TransformData> Transform { get; } = ComponentDefinition.Define(
        "icicle.Transform",
        TransformSchema,
        readRow: static (words, baseWord) =>
        {
            var tb = baseWord + TxTransOff;
            var rb = baseWord + TxRotOff;
            var sb = baseWord + TxScaleOff;
            return new TransformData(
                new Vector3(
                    BitConverter.UInt32BitsToSingle(words[tb]),
                    BitConverter.UInt32BitsToSingle(words[tb + 1]),
                    BitConverter.UInt32BitsToSingle(words[tb + 2])),
                new Vector4(
                    BitConverter.UInt32BitsToSingle(words[rb]),
                    BitConverter.UInt32BitsToSingle(words[rb + 1]),
                    BitConverter.UInt32BitsToSingle(words[rb + 2]),
                    BitConverter.UInt32BitsToSingle(words[rb + 3] ^ TxRotWMask)),
                new Vector3(
                    BitConverter.UInt32BitsToSingle(words[sb] ^ TxScaleXMask),
                    BitConverter.UInt32BitsToSingle(words[sb + 1] ^ TxScaleYMask),
                    BitConverter.UInt32BitsToSingle(words[sb + 2] ^ TxScaleZMask)));
        },
        writeRow: static (Span<uint> words, int baseWord, in TransformData value) =>
        {
            var tb = baseWord + TxTransOff;
            var rb = baseWord + TxRotOff;
            var sb = baseWord + TxScaleOff;
            words[tb] = BitConverter.SingleToUInt32Bits(value.Translation.X);
            words[tb + 1] = BitConverter.SingleToUInt32Bits(value.Translation.Y);
            words[tb + 2] = BitConverter.SingleToUInt32Bits(value.Translation.Z);
            words[rb] = BitConverter.SingleToUInt32Bits(value.Rotation.X);
            words[rb + 1] = BitConverter.SingleToUInt32Bits(value.Rotation.Y);
            words[rb + 2] = BitConverter.SingleToUInt32Bits(value.Rotation.Z);
            words[rb + 3] = BitConverter.SingleToUInt32Bits(value.Rotation.W) ^ TxRotWMask;
            words[sb] = BitConverter.SingleToUInt32Bits(value.Scale.X) ^ TxScaleXMask;
            words[sb + 1] = BitConverter.SingleToUInt32Bits(value.Scale.Y) ^ TxScaleYMask;
            words[sb + 2] = BitConverter.SingleToUInt32Bits(value.Scale.Z) ^ TxScaleZMask;
        },
        requires: [GlobalTransform]);
}
