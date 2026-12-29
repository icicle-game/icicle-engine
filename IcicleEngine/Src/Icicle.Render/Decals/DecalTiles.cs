using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Shaders;

namespace Icicle.Render.Decals;

/// <summary>
/// The Decals a View shows and, for each tile of its picture, which of them may be there. Opaque surfaces walk the list of
/// their tile, on both 3D Render Paths alike. All of it is one uniform block, made on the CPU: there are at most a few hundred
/// boxes, and neither a storage binding nor a pass is to spare.
/// </summary>
internal static class DecalTiles
{
    /// <summary>A View shows this many, the ones that are largest in it.</summary>
    public const int Most = 256;
    private const int Across = 48, Down = 27;
    private const int MaskWords = Most / 32;

    /// <summary>The <c>Decal</c> record. A row holds an axis of the box, over which the box goes from -0.5 to 0.5.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Record(Vector4 X, Vector4 Y, Vector4 Z, uint Material, float Opacity, float FadeScale, float FadeOffset);

    private const int HeaderBytes = 16, RecordBytes = 64;
    private const int TilesAt = HeaderBytes + Most * RecordBytes;
    public const int Bytes = TilesAt + Across * Down * MaskWords * 4;

    private static readonly SharedKey<IGpuBuffer> NoneKey = new(static s => s.CreateBuffer(new GpuBufferDescriptor
    {
        Label = "icicle.decals.none",
        Size = Bytes,
        Usage = GpuBufferUsage.Uniform,
    }));

    /// <summary>The block of a View without Decals.</summary>
    public static IGpuBuffer None(GpuSession session) => session.Shared(NoneKey);

    /// <summary>
    /// <c>icicle_draw::decals</c>. <c>set_footprint</c> says how far the surface goes to the next pixels, for the mips of the textures.
    /// </summary>
    public static readonly string Wesl = $$"""
import icicle_instance_pool::instance_without_decals;
import icicle_material_table::header;
import icicle_pbr_params::load;
import icicle::pbr::surface;
import icicle::shading::{SurfaceInput, DecalLayer};

const most_decals = {{Most}}u;
const tiles_across = {{Across}}u;
const rows_per_tile = {{MaskWords / 4}}u;
const tile_rows = {{Across * Down * MaskWords / 4}}u;

struct Decal {
  x: vec4f,
  y: vec4f,
  z: vec4f,
  material: u32,
  opacity: f32,
  fade_scale: f32,
  fade_offset: f32,
}

struct DecalTiles {
  count: u32,
  unused: u32,
  tiles_per_pixel: vec2f,
  decals: array<Decal, most_decals>,
  masks: array<vec4u, tile_rows>,
}

@group(2) @binding(5) var<uniform> shown: DecalTiles;

var<private> footprint_x: vec3f;
var<private> footprint_y: vec3f;

fn set_footprint(x: vec3f, y: vec3f) {
  footprint_x = x;
  footprint_y = y;
}

// How many words of a tile's mask may have bits.
fn decal_words(instance_flags: u32) -> u32 {
  if (shown.count == 0u || (instance_flags & instance_without_decals) != 0u) { return 0u; }
  return (shown.count + 31u) / 32u;
}

fn decals_at(pixel: vec2f, word: u32) -> u32 {
  let tile = vec2u(pixel * shown.tiles_per_pixel);
  let at = (tile.y * tiles_across + tile.x) * rows_per_tile + word / 4u;
  return shown.masks[min(at, tile_rows - 1u)][word % 4u];
}

// What a Decal lays over the surface at a point.
fn decal_layer(index: u32, on: SurfaceInput) -> DecalLayer {
  let d = shown.decals[index];
  let p = vec3f(dot(d.x.xyz, on.position) + d.x.w, dot(d.y.xyz, on.position) + d.y.w, dot(d.z.xyz, on.position) + d.z.w);
  var layer: DecalLayer;
  if (any(abs(p) > vec3f(0.5))) { return layer; }
  let n = normalize(on.normal);
  let cover = d.opacity * saturate(dot(n, normalize(d.z.xyz)) * d.fade_scale + d.fade_offset);
  if (cover <= 0.0) { return layer; }

  let uv = vec2f(0.5 + p.x, 0.5 - p.y);
  let uv_ddx = vec2f(dot(d.x.xyz, footprint_x), -dot(d.y.xyz, footprint_x));
  let uv_ddy = vec2f(dot(d.x.xyz, footprint_y), -dot(d.y.xyz, footprint_y));
  let right = normalize(d.x.xyz);
  let along = right - n * dot(right, n);
  let params = load(header(d.material).params);
  let s = surface(params, SurfaceInput(
    on.position, n, vec4f(select(right, along, dot(along, along) > 1e-6), 1.0),
    uv, uv_ddx, uv_ddy, uv, uv_ddx, uv_ddy, vec4f(1.0), on.instance, true,
  ));
  layer.cover = cover * saturate(s.alpha);
  layer.normal_cover = select(0.0, layer.cover, params.normal_texture != 0u);
  layer.base_color = s.albedo;
  layer.normal = s.n;
  layer.metallic = s.metallic;
  layer.roughness = s.roughness;
  layer.occlusion = s.occlusion;
  layer.emissive = s.emissive;
  return layer;
}
""";

    /// <summary>What <see cref="LayOver"/> needs at the top of an entry.</summary>
    public const string LayOverImports = "import icicle_draw::decals::{set_footprint, decal_words, decals_at, decal_layer};\n";

    /// <summary>What a shading entry calls after <c>model::surface</c>: lays the Decals over it, for a Shading Model that says how.</summary>
    public static string LayOver(bool taken) => taken
        ? """

fn with_decals(bare: model::Surface, input: SurfaceInput, pixel: vec2f, instance_flags: u32) -> model::Surface {
  var s = bare;
  let words = decal_words(instance_flags);
  for (var word = 0u; word < words; word++) {
    var bits = decals_at(pixel, word);
    while (bits != 0u) {
      let layer = decal_layer(word * 32u + firstTrailingBit(bits), input);
      bits &= bits - 1u;
      if (layer.cover > 0.0) { s = model::decal(s, layer); }
    }
  }
  return s;
}
"""
        : """

fn with_decals(bare: model::Surface, input: SurfaceInput, pixel: vec2f, instance_flags: u32) -> model::Surface {
  return bare;
}
""";

    private readonly record struct Shown(int Index, int Left, int Right, int Top, int Bottom, float Area);

    /// <summary>
    /// Writes the block of a View that is <paramref name="width"/> by <paramref name="height"/> pixels; false when it shows no Decal.
    /// <paramref name="decals"/> are in the order they lie over each other.
    /// </summary>
    public static bool Pack(IReadOnlyList<PlacedDecal> decals, ReadOnlySpan<float> clipFromWorld, ReadOnlySpan<float> planes, uint width, uint height, Span<byte> block)
    {
        var inView = new List<Shown>();
        for (var i = 0; i < decals.Count; i++)
        {
            if (RectOf(decals[i].WorldFromBox, clipFromWorld, planes) is { } r)
                inView.Add(new(i, r.Left, r.Right, r.Top, r.Bottom, r.Area));
        }
        if (inView.Count == 0) return false;
        if (inView.Count > Most)
            inView = [.. inView.OrderByDescending(static s => s.Area).Take(Most).OrderBy(static s => s.Index)];

        block[..Bytes].Clear();
        MemoryMarshal.Write(block, (uint)inView.Count);
        MemoryMarshal.Write(block[8..], new Vector2((float)Across / width, (float)Down / height));
        var records = MemoryMarshal.Cast<byte, Record>(block[HeaderBytes..TilesAt]);
        var masks = MemoryMarshal.Cast<byte, uint>(block[TilesAt..Bytes]);
        for (var i = 0; i < inView.Count; i++)
        {
            var (at, left, right, top, bottom, _) = inView[i];
            records[i] = RecordOf(decals[at]);
            for (var y = top; y <= bottom; y++)
            {
                for (var x = left; x <= right; x++) masks[(y * Across + x) * MaskWords + i / 32] |= 1u << (i % 32);
            }
        }
        return true;
    }

    private static Record RecordOf(PlacedDecal decal)
    {
        Matrix4x4.Invert(decal.WorldFromBox, out var m);
        // Fades out over the last 10 degrees.
        const float Fade = MathF.PI / 18f;
        var edge = MathF.Cos(decal.MaxAngle);
        var scale = decal.MaxAngle >= MathF.PI ? 0f : 1f / MathF.Max(MathF.Cos(MathF.Max(decal.MaxAngle - Fade, 0f)) - edge, 1e-4f);
        return new Record(
            new(m.M11, m.M21, m.M31, m.M41), new(m.M12, m.M22, m.M32, m.M42), new(m.M13, m.M23, m.M33, m.M43),
            decal.Material, decal.Opacity, scale, scale == 0f ? 1f : -edge * scale);
    }

    /// <summary>The tiles a box may be in, or null when it is out of sight.</summary>
    private static (int Left, int Right, int Top, int Bottom, float Area)? RectOf(in Matrix4x4 box, ReadOnlySpan<float> clip, ReadOnlySpan<float> planes)
    {
        Vector3 x = new(box.M11, box.M12, box.M13), y = new(box.M21, box.M22, box.M23), z = new(box.M31, box.M32, box.M33), at = box.Translation;
        for (var p = 0; p < 24; p += 4)
        {
            var n = new Vector3(planes[p], planes[p + 1], planes[p + 2]);
            var reach = 0.5f * (MathF.Abs(Vector3.Dot(n, x)) + MathF.Abs(Vector3.Dot(n, y)) + MathF.Abs(Vector3.Dot(n, z)));
            if (Vector3.Dot(n, at) + planes[p + 3] < -reach) return null;
        }

        Vector2 low = new(float.PositiveInfinity), high = new(float.NegativeInfinity);
        for (var i = 0; i < 8; i++)
        {
            var c = at + x * ((i & 1) - 0.5f) + y * ((i >> 1 & 1) - 0.5f) + z * ((i >> 2) - 0.5f);
            var w = clip[3] * c.X + clip[7] * c.Y + clip[11] * c.Z + clip[15];
            // A corner behind the eye: the box may be anywhere.
            if (w <= 1e-4f) (low, high) = (new(-1f), new(1f));
            else
            {
                var ndc = new Vector2(clip[0] * c.X + clip[4] * c.Y + clip[8] * c.Z + clip[12], clip[1] * c.X + clip[5] * c.Y + clip[9] * c.Z + clip[13]) / w;
                (low, high) = (Vector2.Min(low, ndc), Vector2.Max(high, ndc));
            }
        }
        (low, high) = (Vector2.Clamp(low, new(-1f), new(1f)), Vector2.Clamp(high, new(-1f), new(1f)));
        static int Tile(float part, int count) => Math.Clamp((int)(part * count), 0, count - 1);
        return (Tile(low.X * 0.5f + 0.5f, Across), Tile(high.X * 0.5f + 0.5f, Across), Tile(0.5f - high.Y * 0.5f, Down), Tile(0.5f - low.Y * 0.5f, Down),
            (high.X - low.X) * (high.Y - low.Y));
    }
}
