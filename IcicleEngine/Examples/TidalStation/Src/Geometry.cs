using System;
using System.Collections.Generic;
using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

internal readonly record struct Vertex(Vector3 Position, Vector3 Normal, uint Color, uint Finish);

// Build the static lighting and draw buffers from exactly the scene meshes used for picking.
internal sealed partial class Station
{
    internal readonly List<Vertex> Vertices = [];
    internal readonly List<uint> Indices = [];

    internal readonly List<(Entity Entity, int Start, MeshData Mesh, Vertex[] Buffer)> Rotors = [];
    internal readonly Dictionary<Entity, (int Start, MeshData Mesh, float[] Matrix, bool Rotor)> Parts = [];
    internal static readonly QuerySpec MeshQuery = new([QueryTerm.Read(MeshRendererComponents.MeshRenderer),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility), QueryTerm.Read(CoreComponents.GlobalTransform)]);

    internal BakedTexture Atlas { get; }
    internal BakedTexture Rock { get; }
    internal BakedTexture Branches { get; }

    internal Station(World world)
    {
        var assets = world.GetObjectResource<AssetStore>(CoreResources.Assets)!;
        Dictionary<string,object?>? displays = null;
        world.Query(new QuerySpec([QueryTerm.Read(Game.Displays)])).ForEach((_, row) =>
            displays = row.Read(Game.Displays));
        BakedTexture Map(string field) => assets.GetData((uint)displays![field]!) as BakedTexture
            ?? throw new InvalidOperationException($"Missing station texture {field}.");
        Atlas = Map("atlas");
        Rock = Map("rock");
        Branches = Map("branches");
        var hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        var renderer = MeshRendererComponents.MeshRenderer;
        var visibility = VisibilityComponents.InheritedVisibility;
        world.Query(MeshQuery).ForEach((entity, row) =>
        {
            if (!VisibilityComponents.Drawn((string)row.Read(visibility)!["state"]!, hidden, entity)) return;
            var handle = (uint)row.Read(renderer)!["mesh"]!;
            if (assets.GetData(handle) is not MeshData mesh)
            {
                var info = assets.GetInfo(handle);
                throw new InvalidOperationException($"Missing station mesh {handle} {info?.Ref} {info?.State} {info?.Error}");
            }
            var matrix = TransformMath.CurrentGlobalMatrix(world, entity);
            var rotor = row.Has(Game.Rotor);
            if (rotor) Rotors.Add((entity, Vertices.Count, mesh, new Vertex[mesh.Positions.Length / 3]));
            Parts.Add(entity, (Vertices.Count, mesh, matrix, rotor));
            Append(mesh, matrix);
        });
    }

    private void Append(MeshData mesh, float[] m)
    {
        uint first = (uint)Vertices.Count;
        var vertices = new Vertex[mesh.Positions.Length / 3];
        Transform(mesh, m, vertices);
        Vertices.AddRange(vertices);
        foreach (var section in mesh.Sections)
        {
            int end = section.FirstCluster + (section.LeafClusterCount ?? section.ClusterCount);
            for (int c = section.FirstCluster; c < end; c++)
            {
                int start = (int)mesh.Clusters[c * 4];
                int triangles = (int)mesh.Clusters[c * 4 + 1];
                int count = (int)mesh.Clusters[c * 4 + 3] * 3;
                for (int i = 0; i < count; i++)
                    Indices.Add(first + mesh.ClusterVertices[start + mesh.ClusterTriangles[triangles + i]]);
            }
        }
    }
    internal static void Transform(MeshData mesh, float[] m, Span<Vertex> vertices)
    {
        Matrix4x4 transform = new(m[0], m[4], m[8], 0, m[1], m[5], m[9], 0,
            m[2], m[6], m[10], 0, m[3], m[7], m[11], 1);
        if (!Matrix4x4.Invert(transform, out var inverse))
        {
            vertices.Clear();
            return;
        }
        var normal = Matrix4x4.Transpose(inverse);
        for (int i = 0; i < vertices.Length; i++)
        {
            var p = new Vector3(mesh.Positions.AsSpan(i * 3, 3));
            var n = new Vector3(mesh.Normals.AsSpan(i * 7, 3));
            n = Vector3.Normalize(Vector3.TransformNormal(n, normal));
            // ExportStation stores surface treatment and water depth (metres) in UV0.
            float treatment = BitConverter.UInt32BitsToSingle(mesh.Attributes[i * 3]);
            uint finish = (uint)treatment;
            if (finish == 10)
            {
                // Carry the branch UV in the unused upper bits of the treatment word.
                float v = BitConverter.UInt32BitsToSingle(mesh.Attributes[i * 3 + 1]);
                finish |= (uint)MathF.Round((treatment - 10) * 8190) << 8 | (uint)MathF.Round(v * 4095) << 20;
            }
            if (finish == 8) n.Z = BitConverter.UInt32BitsToSingle(mesh.Attributes[i * 3 + 1]);
            uint rgba = mesh.Attributes[i * 3 + 2];
            uint rgb = ((rgba & 255) << 16) | (rgba & 0xff00) | ((rgba >> 16) & 255);
            vertices[i] = new(Vector3.Transform(p, transform), n, rgb, finish);
        }
    }
}
