using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Gi;
using Icicle.Render.Pools;

internal sealed partial class Station
{
    // Use the same structural triangles for the BVH and the camera. Skip screws,
    // labels and outdoor scenery beyond the windows when tracing diffuse paths.
    internal LightmapProbeGrid BakeLighting()
    {
        var groups = new Dictionary<uint,List<Vertex>>();
        for (int i = 0; i < Indices.Count; i += 3)
        {
            var a = Vertices[(int)Indices[i]];
            if ((a.Finish & 255) is 7 or 8 or 9 or 10 or 12 or 13 or 15 || a.Position.Z is < -86 or > 2 || MathF.Abs(a.Position.X)>16) continue;
            var b = Vertices[(int)Indices[i+1]];
            var c = Vertices[(int)Indices[i+2]];
            float area2 = Vector3.Cross(b.Position-a.Position,c.Position-a.Position).LengthSquared();
            if (area2 < (a.Finish == 6 ? .0004f : .038f)) continue;
            uint key = a.Color | a.Finish << 24;
            if (!groups.TryGetValue(key,out var list)) groups[key] = list = [];
            list.Add(a); list.Add(b); list.Add(c);
        }

        var meshes = new List<LightmapBakeInstance>();
        foreach (var (paint, vertices) in groups)
        {
            var positions = new float[vertices.Count*3];
            var normals = new float[positions.Length];
            var indices = new int[vertices.Count];
            for (int i = 0; i < vertices.Count; i++)
            {
                vertices[i].Position.CopyTo(positions,i*3);
                vertices[i].Normal.CopyTo(normals,i*3);
                indices[i] = i;
            }
            static float Linear(uint x) => (x&255)*(x&255)/65025f;
            var baseColor = new Vector3(Linear(paint>>16), Linear(paint>>8), Linear(paint));
            var emission = (paint>>24) switch
            {
                6 => baseColor*3.6f,
                11 => new Vector3(.025f,.68f,.53f),
                _ => Vector3.Zero,
            };
            if (paint>>24 == 3) baseColor *= .35f;
            meshes.Add(new()
            {
                Id = paint, Mesh = Primitives.BuildMeshData(positions,normals,new Vector2[indices.Length],indices),
                World = [1,0,0,0, 0,1,0,0, 0,0,1,0], ReceiveLightmap = false,
                Albedo = (baseColor.X,baseColor.Y,baseColor.Z),
                Emissive = (emission.X,emission.Y,emission.Z),
            });
        }
        return LightmapBaker.Bake(new()
        {
            Instances = meshes,
            ImportanceVolumes = [new([-13.25f,.22f,-83.55f, 13.25f,14.15f,.45f], 1, 1.32f)],
            Settings = new() { Samples = 32, ProbeBudget = 17000, Bounces = 1 },
            Lights = [SceneLight.Directional(new(-.822f,.429f,.371f), new(12.25f,8.2f,4.46f))],
            SkyColor = (.47f,.62f,.85f), GroundColor = (.14f,.17f,.18f),
        }).Probes!;
    }
}

internal sealed partial class StationRenderer
{
    private readonly IGpuTextureView _irradiance;
    private readonly Vector3 _origin, _step;

    private IGpuTextureView UploadLighting(LightmapProbeGrid grid)
    {
        var (x,y,z) = grid.Dims;
        var size = new GpuExtent3D((uint)x,(uint)y,(uint)z);
        var volume = Keep(_device.CreateTexture(new()
        {
            Label = "Station indirect light", Format = GpuTextureFormat.Rgba16Float, Size = size,
            Dimension = GpuTextureDimension.D3, Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.TextureBinding,
        }));
        var values = new Half[x*y*z*4];
        for (int i = 0; i < x*y*z; i++)
        for (int j = 0; j < 3; j++)
            values[i*4+j] = (Half)grid.Irradiance[i*3+j];
        _device.Queue.WriteTexture(new() { Texture = volume }, MemoryMarshal.AsBytes(values.AsSpan()),
            new() { BytesPerRow = (uint)x*8, RowsPerImage = (uint)y }, size);
        return Keep(volume.CreateView());
    }
}
