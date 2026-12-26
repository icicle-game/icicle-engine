using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Render.Pools;

namespace Icicle.Render.Deform;

/// <summary>
/// Where a deformer can put the vertices of a mesh, without reading them back from the GPU: per Joint the bind-pose
/// vertices it moves, widened by what the Morph Targets add. Skinning only averages, so a posed vertex never leaves
/// the box around the moved Joint spheres.
/// </summary>
internal sealed class PosedReach
{
    private readonly record struct JointReach(int Skeleton, Matrix4x4 InverseBind, Vector3 Center, float Radius);

    private readonly List<JointReach> _joints = [];
    private readonly float _morphReach;

    public PosedReach(BakedMesh mesh)
    {
        var positions = MemoryMarshal.Cast<float, Vector3>(mesh.Positions);
        if (mesh.MorphDeltas is { } morph)
        {
            var deltas = MemoryMarshal.Cast<float, Vector3>(morph.Positions);
            for (var v = 0; v < positions.Length; v++)
            {
                var reach = 0f;
                for (var d = (int)morph.Offsets[v]; d < morph.Offsets[v + 1]; d++) reach += deltas[d].Length();
                _morphReach = MathF.Max(_morphReach, reach);
            }
        }
        if (mesh.Skin is not { } skin || mesh.Joints is not { } joints || mesh.Weights is not { } weights) return;

        var inverseBind = MemoryMarshal.Cast<float, Matrix4x4>(skin.InverseBindMatrices);
        var boxes = new (Vector3 Min, Vector3 Max)[inverseBind.Length];
        Array.Fill(boxes, (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity)));
        for (var i = 0; i < 4 * positions.Length; i++)
        {
            if (weights[i] == 0) continue;
            if (joints[i] >= boxes.Length)
                throw new ArgumentOutOfRangeException(nameof(mesh), $"Vertex {i / 4} moves with Joint {joints[i]}, but the Skin has {boxes.Length}.");
            ref var box = ref boxes[joints[i]];
            box = (Vector3.Min(box.Min, positions[i / 4]), Vector3.Max(box.Max, positions[i / 4]));
        }
        for (var j = 0; j < boxes.Length; j++)
        {
            var (min, max) = boxes[j];
            if (min.X > max.X) continue;
            var skeleton = skin.SkeletonIndices is { } map && j < map.Length ? (int)map[j] : j;
            _joints.Add(new JointReach(skeleton, inverseBind[j], (min + max) * 0.5f, (max - min).Length() * 0.5f));
        }
    }

    /// <summary>
    /// The world sphere around the posed vertices. <paramref name="joints"/> starts at the Skeleton's row-major 3×4
    /// world matrices and is empty for an Instance without one, which keeps its bind pose.
    /// </summary>
    public (Vector3 Center, float Radius) SphereOf(in InstancePick pick, ReadOnlySpan<float> joints, float morphWeight)
    {
        var morph = _morphReach * morphWeight;
        if (joints.IsEmpty || _joints.Count == 0) return (pick.Center, pick.Radius + morph * pick.Scale);

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var joint in _joints)
        {
            var at = 12 * joint.Skeleton;
            // Without an Entity for the Joint the GPU reads past the Skeleton, and the vertices may land anywhere.
            if (at + 12 > joints.Length) return (Vector3.Zero, float.PositiveInfinity);
            var m = joints.Slice(at, 12);
            var skin = joint.InverseBind * new Matrix4x4(
                m[0], m[4], m[8], 0f,
                m[1], m[5], m[9], 0f,
                m[2], m[6], m[10], 0f,
                m[3], m[7], m[11], 1f);
            var center = Vector3.Transform(joint.Center, skin);
            var half = (joint.Radius + morph) * new Vector3(
                new Vector3(skin.M11, skin.M21, skin.M31).Length(),
                new Vector3(skin.M12, skin.M22, skin.M32).Length(),
                new Vector3(skin.M13, skin.M23, skin.M33).Length());
            min = Vector3.Min(min, center - half);
            max = Vector3.Max(max, center + half);
        }
        return ((min + max) * 0.5f, (max - min).Length() * 0.5f);
    }
}
