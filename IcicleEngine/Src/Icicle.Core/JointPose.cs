using System.Numerics;

namespace Icicle.Core;

/// <summary>
/// The write path of a Pose Modifier: writes Joint local rotations and re-places the affected subtree under its
/// parent's GlobalTransform, so the subtree's GlobalTransforms are consistent again.
/// Either <see cref="Rotate"/> one Joint at a time, or <see cref="SetRotation"/> a batch and then
/// <see cref="Place"/> their common root once.
/// </summary>
/// <param name="nodes">Writes Transform and GlobalTransform; locating a Joint here marks its chunk changed.</param>
/// <param name="globals">Reads GlobalTransform.</param>
/// <param name="parents">Reads ChildOf.</param>
/// <param name="hierarchy">The System's Hierarchy.</param>
public readonly struct JointPose(Query nodes, Query globals, Query parents, IHierarchy hierarchy)
{
    private static readonly int TxRotOff = CoreComponents.Transform.Schema.GetField("rotation").WordOffset;
    private static readonly uint TxRotWMask = CoreComponents.Transform.Schema.GetField("rotation").Field.Mask![3];
    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;
    private static readonly int ChildOfParentOff = CoreComponents.ChildOf.Schema.GetField("parent").WordOffset;

    /// <summary>The ChildOf parent of <paramref name="entity"/>, or <see langword="null"/> for a root.</summary>
    public static Entity? ParentOf(Query parents, Entity entity)
    {
        var loc = new RowLocation();
        if (!parents.Locate(entity, ref loc) || loc.Chunk is null ||
            !loc.Chunk.TryGetColumn(CoreComponents.ChildOf, out var col))
            return null;
        var at = loc.Row * col.StrideWords + ChildOfParentOff;
        var p = new Entity(col.Words[at] | ((ulong)col.Words[at + 1] << 32));
        return p.IsNone ? null : p;
    }

    /// <summary>Copies the row-major 3x4 GlobalTransform of <paramref name="entity"/> into <paramref name="matrix"/>.</summary>
    public static bool TryGetGlobal(Query globals, Entity entity, Span<float> matrix)
    {
        var loc = new RowLocation();
        if (entity.IsNone || !globals.Locate(entity, ref loc) || loc.Chunk is null ||
            !loc.Chunk.TryGetColumn(CoreComponents.GlobalTransform, out var col))
            return false;
        col.Floats.Slice(loc.Row * col.StrideWords + GtMatrixOff, 12).CopyTo(matrix);
        return true;
    }

    /// <summary>Reads the world-space translation of <paramref name="entity"/>'s GlobalTransform.</summary>
    public static bool TryGetWorldPosition(Query globals, Entity entity, out Vector3 position)
    {
        var loc = new RowLocation();
        if (entity.IsNone || !globals.Locate(entity, ref loc) || loc.Chunk is null ||
            !loc.Chunk.TryGetColumn(CoreComponents.GlobalTransform, out var col))
        {
            position = default;
            return false;
        }
        var b = loc.Row * col.StrideWords + GtMatrixOff;
        var m = col.Floats;
        position = new Vector3(m[b + 3], m[b + 7], m[b + 11]);
        return true;
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> naming <paramref name="entity"/> and <paramref name="field"/>
    /// when any of <paramref name="values"/> is NaN or infinite. A Pose Modifier checks every input it reads, so a
    /// non-finite input fails the Step instead of being skipped or written into the pose.
    /// </summary>
    public static void RequireFinite(string modifier, Entity entity, string field, params ReadOnlySpan<float> values)
    {
        foreach (var v in values)
        {
            if (!float.IsFinite(v))
                throw new InvalidOperationException($"{modifier} on {entity} has a non-finite {field}.");
        }
    }

    /// <inheritdoc cref="RequireFinite(string, Entity, string, ReadOnlySpan{float})"/>
    public static void RequireFinite(string modifier, Entity entity, string field, Vector3 value) =>
        RequireFinite(modifier, entity, field, value.X, value.Y, value.Z);

    /// <summary>Copies the GlobalTransform of <paramref name="entity"/>'s parent; <see langword="false"/> for a root.</summary>
    public bool TryGetParentGlobal(Entity entity, Span<float> matrix) =>
        ParentOf(parents, entity) is { } parent && TryGetGlobal(globals, parent, matrix);

    /// <summary>Reads <paramref name="joint"/>'s local Transform; like a write, this marks its chunk changed.</summary>
    public bool TryGetLocal(Entity joint, out TransformData local)
    {
        var loc = new RowLocation();
        if (!nodes.Locate(joint, ref loc) || loc.Chunk is null ||
            !loc.Chunk.TryGetColumn(CoreComponents.Transform, out var col))
        {
            local = default;
            return false;
        }
        local = col.Get<TransformData>(loc.Row);
        return true;
    }

    /// <summary>Writes <paramref name="joint"/>'s local rotation without re-placing anything.</summary>
    public bool SetRotation(Entity joint, in Vector4 rotation)
    {
        var loc = new RowLocation();
        if (!nodes.Locate(joint, ref loc) || loc.Chunk is null ||
            !loc.Chunk.TryGetColumn(CoreComponents.Transform, out var col))
            return false;
        var words = col.Words;
        var at = loc.Row * col.StrideWords + TxRotOff;
        words[at] = FieldSchema.FloatToCanonicalBits(rotation.X);
        words[at + 1] = FieldSchema.FloatToCanonicalBits(rotation.Y);
        words[at + 2] = FieldSchema.FloatToCanonicalBits(rotation.Z);
        words[at + 3] = FieldSchema.FloatToCanonicalBits(rotation.W) ^ TxRotWMask;
        return true;
    }

    /// <summary>Writes <paramref name="joint"/>'s local rotation and re-places its subtree.</summary>
    public bool Rotate(Entity joint, in Vector4 rotation)
    {
        if (!SetRotation(joint, rotation)) return false;
        Place(joint);
        return true;
    }

    /// <summary>Recomputes the GlobalTransforms of <paramref name="root"/> and its descendants under its parent.</summary>
    public void Place(Entity root)
    {
        Span<float> parent = stackalloc float[12];
        var hasParent = TryGetParentGlobal(root, parent);
        TransformMath.PlaceSubtree(root, nodes, hierarchy, hasParent ? parent : ReadOnlySpan<float>.Empty);
    }
}
