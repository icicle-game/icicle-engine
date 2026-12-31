using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;

namespace Icicle.Render.Fog;

/// <summary>The visible <c>icicle.FogVolume</c>s of a World, packed as <see cref="VolumetricFog"/> reads them.</summary>
public static class FogVolumes
{
    /// <summary>A Scene shows this many, the ones of the highest priority.</summary>
    public const int Most = 64;

    /// <summary>The <c>FogVolume</c> record. A row holds an axis of the Volume and how far along it the world's origin lies.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Record(
        Vector4 AxisX, Vector4 AxisY, Vector4 AxisZ, Vector3 HalfExtents, uint Shape, Vector3 Color, float Density, float BlendRadius, uint Unbound, float Reach, float Unused);

    public static readonly int RecordBytes = Marshal.SizeOf<Record>();

    // Shape: 0 = box, 1 = ellipsoid, 2 = capsule, as `fog_volume_distance` tells them apart.
    internal const string Wesl = """
struct FogVolume {
  axis_x: vec4f,
  axis_y: vec4f,
  axis_z: vec4f,
  half_extents: vec3f,
  shape: u32,
  color: vec3f,
  density: f32,
  blend_radius: f32,
  unbound: u32,
  reach: f32,
  unused: f32,
}

// How far outside the Volume a point is: `VolumeMath.EvaluateVolumeSdf` in C#.
fn fog_volume_distance(v: FogVolume, world: vec3f) -> f32 {
  let p = vec3f(dot(v.axis_x.xyz, world) + v.axis_x.w, dot(v.axis_y.xyz, world) + v.axis_y.w, dot(v.axis_z.xyz, world) + v.axis_z.w);
  let h = v.half_extents;
  if (v.shape == 0u) {
    let q = abs(p) - h;
    return length(max(q, vec3f(0.0))) + min(max(q.x, max(q.y, q.z)), 0.0);
  }
  if (v.shape == 1u) {
    let k = length(p / h);
    if (k < 1e-4) { return -min(h.x, min(h.y, h.z)); }
    return k * (k - 1.0) / max(length(p / (h * h)), 1e-6);
  }
  return length(vec3f(p.x, p.y - clamp(p.y, -h.y, h.y), p.z)) - h.x;
}

fn fog_volume_density(v: FogVolume, world: vec3f) -> f32 {
  if (v.unbound != 0u) { return v.density; }
  let dist = fog_volume_distance(v, world);
  if (dist <= 0.0) { return v.density; }
  if (dist >= v.blend_radius) { return 0.0; }
  let t = 1.0 - dist / v.blend_radius;
  return v.density * t * t * (3.0 - 2.0 * t);
}

""";

    private static readonly QuerySpec Query = new(
    [
        QueryTerm.Read(LightingComponents.FogVolume),
        QueryTerm.Read(VolumeComponents.Volume),
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ]);

    private static readonly ColumnField<float> Density = LightingComponents.FogVolume.Schema.Column<float>("density");
    private static readonly ColumnField<Vector3> Color = LightingComponents.FogVolume.Schema.Column<Vector3>("color");

    /// <summary>The records, <paramref name="previous"/> itself when nothing changed, and how many Volumes were left out.</summary>
    internal static (byte[] Records, int NotShown) Extract(World world, RenderHiddenState? hidden, Func<Vector3> camera, byte[]? previous)
    {
        var volumes = VolumeMath.Collect<Vector4>(world.Query(Query), (Chunk chunk, int row, out Vector4 fog) =>
        {
            fog = default;
            if (!chunk.TryGetColumn(LightingComponents.FogVolume, out var fogColumn) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visible) ||
                !VisibilityComponents.Drawn(visible, row, hidden, chunk.Entities[row]))
                return false;
            fog = new Vector4(fogColumn.Get(Color, row), fogColumn.Get(Density, row));
            return fog.W != 0f;
        });
        // Over a surface that is drawn one looks at that and not at the fog under it, wherever along it the camera is.
        volumes = VolumesAtCamera.Place(world, volumes, camera, static (placed, eye) =>
            placed with { Volume = placed.Volume with { Weight = (float)placed.WeightAt(new Vector3(placed.Matrix[3], eye.Y, placed.Matrix[11])) } });
        if (volumes.Count == 0) return ([], 0);

        var shown = Math.Min(volumes.Count, Most);
        var records = new byte[shown * RecordBytes];
        var into = MemoryMarshal.Cast<byte, Record>(records.AsSpan());
        var used = 0;
        // In blend order the highest priority comes last.
        foreach (var volume in volumes.TakeLast(shown))
        {
            if (Pack(volume) is { } record) into[used++] = record;
        }
        if (used < shown) Array.Resize(ref records, used * RecordBytes);
        return (previous is not null && records.AsSpan().SequenceEqual(previous) ? previous : records, volumes.Count - shown);
    }

    /// <summary>Null for a Volume that is nowhere: one scaled to nothing, or of no weight.</summary>
    private static Record? Pack(PlacedVolume<Vector4> placed)
    {
        var (volume, m, fog) = (placed.Volume, placed.Matrix, placed.Data);
        Vector3 x = new(m[0], m[4], m[8]), y = new(m[1], m[5], m[9]), z = new(m[2], m[6], m[10]), at = new(m[3], m[7], m[11]);
        var scale = new Vector3(x.Length(), y.Length(), z.Length());
        var density = fog.W * Math.Clamp(volume.Weight, 0f, 1f);
        if (density == 0f || (!volume.IsUnbound && MathF.Min(scale.X, MathF.Min(scale.Y, scale.Z)) <= 1e-8f)) return null;

        var radius = MathF.Max(volume.Radius, 1e-4f);
        var (shape, half) = volume.Shape switch
        {
            VolumeShape.Box => (0u, Vector3.Max(volume.HalfExtents, Vector3.Zero) * scale),
            VolumeShape.Sphere => (1u, radius * scale),
            _ => (2u, new Vector3(radius * MathF.Max(scale.X, scale.Z), MathF.Max(volume.HalfHeight, 0f) * scale.Y, 0f)),
        };
        var blend = MathF.Max(volume.BlendRadius, 0f);
        var reach = blend + (shape == 2u ? half.X + half.Y : half.Length());
        static Vector4 Row(Vector3 axis, float length, Vector3 at)
        {
            var unit = axis / MathF.Max(length, 1e-8f);
            return new Vector4(unit, -Vector3.Dot(unit, at));
        }
        return new Record(
            Row(x, scale.X, at), Row(y, scale.Y, at), Row(z, scale.Z, at),
            half, shape, new Vector3(fog.X, fog.Y, fog.Z), density, blend, volume.IsUnbound ? 1u : 0u, reach, 0f);
    }
}
