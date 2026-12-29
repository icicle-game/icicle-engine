using System.Numerics;
using Icicle.Gpu;
using Icicle.Render.Extract;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>
/// The last layer of the shadow map array: a square grid of tiles, 6 per shadow-casting PointLight (one per cube face) and 1
/// per SpotLight. Owns the tile budget, the grid and per-tile Reversed-Z matrices, the <c>LocalShadowUniforms</c> block,
/// and the WGSL that samples a tile with its bias.
/// </summary>
public static class LocalShadowAtlas
{
    public const int MaxTiles = 64;
    private const int HeaderFloats = 4;
    private const int TileFloats = 24;
    /// <summary>How many texels past its edges the cube face of a small PointLight shows, and that of one with soft shadows.</summary>
    private const int FaceMargin = 1, SoftFaceMargin = SoftShadows.WidestOfLamp + 1;
    public const int UniformBytes = (HeaderFloats + MaxTiles * TileFloats) * sizeof(float);

    /// <summary>A light that asks for shadow tiles; <c>Index</c> is its place in the light buffer.</summary>
    public readonly record struct Request(int Index, LocalShadowLight Light);

    /// <summary>One atlas tile of caster <c>Caster</c> (its index in the caster list): its pixel rect in the layer and the clip-from-world matrix it renders with.</summary>
    public readonly record struct Tile(int Index, int Caster, uint X, uint Y, uint Size, float[] ClipFromWorld);

    /// <summary>
    /// Tile budget. In order, a PointLight request takes the next 6 tiles and a SpotLight request the next 1 while they
    /// fit in <see cref="MaxTiles"/>; one that no longer fits gets none and a later, smaller one may still fit. Other kinds
    /// get none. Writes each granted light's shadow slot (first tile + 1) to <c>slots[request.Index]</c>, leaving the others
    /// untouched, and returns the granted casters in order.
    /// </summary>
    public static List<LocalShadowCaster> Allocate(ReadOnlySpan<Request> requests, Span<uint> slots)
    {
        var casters = new List<LocalShadowCaster>();
        var nextTile = 0;
        foreach (var r in requests)
        {
            var kind = r.Light.Kind;
            if (kind != LightingComponents.KindPoint && kind != LightingComponents.KindSpot) continue;
            var needed = kind == LightingComponents.KindPoint ? 6 : 1;
            if (nextTile + needed > MaxTiles) continue;
            var tileBase = nextTile;
            nextTile += needed;
            slots[r.Index] = (uint)(tileBase + 1);
            casters.Add(new LocalShadowCaster(r.Light, tileBase, needed));
        }
        return casters;
    }

    /// <summary>Returns the dimensionless frustum span factor (world width per meter of depth) for a SpotLight or PointLight shadow tile.</summary>
    public static float FrustumSpanScale(uint kind, float outerAngle)
    {
        if (kind == LightingComponents.KindSpot)
        {
            var fovY = Math.Clamp(2.0 * outerAngle, 0.02, Math.PI - 0.02);
            return (float)(2.0 * Math.Tan(fovY * 0.5));
        }
        if (kind == LightingComponents.KindPoint)
            return 2.0f;
        return 0f;
    }

    /// <summary>
    /// Lays the casters' tiles out on the grid of a square <paramref name="atlasSize"/> layer and writes the
    /// <c>LocalShadowUniforms</c> block (<see cref="UniformBytes"/> / 4 floats) into <paramref name="uniforms"/>. Replaces
    /// <paramref name="tiles"/> with one entry per written tile, in caster order. Tiles past <see cref="MaxTiles"/> are
    /// dropped. Returns the tile count; at 0 the atlas is unused and <paramref name="uniforms"/> is left as it was.
    /// </summary>
    /// <param name="layer">The layer of the shadow map array the shader finds the atlas in.</param>
    public static int Layout(IReadOnlyList<LocalShadowCaster> casters, int atlasSize, int layer, Span<float> uniforms, List<Tile> tiles)
    {
        tiles.Clear();
        var totalTiles = 0;
        for (var i = 0; i < casters.Count; i++) totalTiles += casters[i].TileCount;
        totalTiles = Math.Min(totalTiles, MaxTiles);
        if (totalTiles == 0) return 0;

        var gridDim = GridDim(totalTiles);
        var tilePx = Math.Max(1, atlasSize / gridDim);
        var invAtlas = 1f / atlasSize;
        var uSize = tilePx * invAtlas;

        var block = uniforms[..(UniformBytes / sizeof(float))];
        block.Clear();
        block[0] = totalTiles;
        block[1] = invAtlas;
        block[2] = layer;
        block[3] = 1f / tilePx;

        for (var ci = 0; ci < casters.Count; ci++)
        {
            var caster = casters[ci];
            if (caster.TileBase >= MaxTiles) continue;
            var light = caster.Light;
            var faces = Math.Min(caster.TileCount, MaxTiles - caster.TileBase);
            for (var f = 0; f < faces; f++)
            {
                var tileIdx = caster.TileBase + f;
                var tx = (uint)((tileIdx % gridDim) * tilePx);
                var ty = (uint)((tileIdx / gridDim) * tilePx);
                var mat = light.Kind == LightingComponents.KindPoint
                    ? PointLightFaceClipFromWorld(light.Position, light.Range, f, tilePx, light.SourceRadius > 0f ? SoftFaceMargin : FaceMargin)
                    : SpotLightClipFromWorld(light.Position, light.Direction, light.Range, light.OuterAngle);

                var uAt = HeaderFloats + tileIdx * TileFloats;
                mat.CopyTo(block.Slice(uAt, 16));
                block[uAt + 16] = tx * invAtlas;
                block[uAt + 17] = ty * invAtlas;
                block[uAt + 18] = uSize;
                block[uAt + 19] = uSize;
                var (near, far) = DepthRange(light.Range);
                block[uAt + 20] = (float)(near / (far - near));
                block[uAt + 21] = light.SourceRadius;
                tiles.Add(new Tile(tileIdx, ci, tx, ty, (uint)tilePx, mat));
            }
        }
        return totalTiles;
    }

    private static readonly SharedKey<IGpuBuffer> EmptyUniformsKey = new(static s =>
    {
        var buffer = s.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.localShadows.dummy",
            Size = UniformBytes,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        s.Device.Queue.WriteBuffer(buffer, 0, new byte[UniformBytes]);
        return buffer;
    });

    /// <summary>This session's all-zero uniform block, bound when a frame renders no local shadows.</summary>
    public static IGpuBuffer EmptyUniforms(GpuSession session) => session.Shared(EmptyUniformsKey);

    /// <summary>
    /// <c>icicle_draw</c> lib fragment: the uniform block structs and <c>local_shadow</c>, which biases the shaded point,
    /// picks the tile (the cube face for a PointLight) and compares against the atlas layer. Expects the lib's <c>GpuLight</c>,
    /// <c>shadow_map</c>, <c>shadow_sampler</c> and <c>local_shadows</c>.
    /// </summary>
    internal static readonly string Wesl = $$"""
struct LocalShadowTile {
  clip_from_world: mat4x4f,
  atlas_rect: vec4f,
  // Turns a depth back into 1 / meters when added to it.
  depth_shift: f32,
  // The radius of the blur a meter behind something that is a meter from the light, 0 for hard shadows.
  softness: f32,
}

struct LocalShadowUniforms {
  info: vec4f,
  tiles: array<LocalShadowTile, {{MaxTiles}}>,
}

// Where a shaded point is in the tile a light sees it in, moved off its surface by the bias. Its count is 0 where no tile shows it.
struct LocalPlace {
  tile: u32,
  count: u32,
  world: vec3f,
  clip: vec4f,
  // Of a texel, in meters for each meter from the light.
  width: f32,
}

fn local_place(gl: GpuLight, kind: u32, world_pos: vec3f, normal: vec3f, dir: vec3f, dist: f32) -> LocalPlace {
  var none: LocalPlace;
  let shadow_slot = bitcast<u32>(gl.spot_outer.y);
  if (shadow_slot == 0u) { return none; }
  let n_len_sq = dot(normal, normal);
  let n = select(dir, normal * inverseSqrt(max(n_len_sq, 1e-12)), n_len_sq > 1e-12);
  let bias_dir = select(dir, n, dot(n, dir) > 0.0);
  let base_span = select(2.0, gl.spot_outer.w, gl.spot_outer.w > 0.0);
  let margin = select({{FaceMargin}}.0, {{SoftFaceMargin}}.0, local_shadows.tiles[min(shadow_slot, {{MaxTiles}}u) - 1u].softness > 0.0);
  let span_scale = select(base_span, base_span * (1.0 + 2.0 * margin * local_shadows.info.w), kind == light_point);
  let world_bias = max(gl.spot_outer.z, 1.5 * dist * span_scale * local_shadows.info.w);
  let biased_pos = world_pos + bias_dir * world_bias;
  var tile_idx = shadow_slot - 1u;
  if (kind == light_point) {
    let v = biased_pos - gl.pos_range.xyz;
    let av = abs(v);
    var face = 0u;
    if (av.x >= av.y && av.x >= av.z) {
      face = select(1u, 0u, v.x >= 0.0);
    } else if (av.y >= av.z) {
      face = select(3u, 2u, v.y >= 0.0);
    } else {
      face = select(5u, 4u, v.z >= 0.0);
    }
    tile_idx += face;
  }
  let tile_count = u32(local_shadows.info.x + 0.5);
  if (tile_idx >= tile_count || tile_idx >= {{MaxTiles}}u) { return none; }
  let clip = local_shadows.tiles[tile_idx].clip_from_world * vec4f(biased_pos, 1.0);
  if (clip.w <= 0.0 || any(abs(clip.xy) > vec2f(clip.w)) || clip.z <= 0.0 || clip.z > clip.w) { return none; }
  return LocalPlace(tile_idx, 1u, biased_pos, clip, span_scale * local_shadows.info.w);
}

fn atlas_uv(tile: u32, clip: vec4f) -> vec2f {
  let rect = local_shadows.tiles[tile].atlas_rect;
  return rect.xy + (clip.xy / clip.w * vec2f(0.5, -0.5) + 0.5) * rect.zw;
}

fn local_shadow(gl: GpuLight, kind: u32, world_pos: vec3f, normal: vec3f, dir: vec3f, dist: f32) -> f32 {
  let place = local_place(gl, kind, world_pos, normal, dir, dist);
  if (place.count == 0u) { return 1.0; }
  let rect = local_shadows.tiles[place.tile].atlas_rect;
  let half_texel = 0.5 * local_shadows.info.y;
  let uv = clamp(atlas_uv(place.tile, place.clip), rect.xy + half_texel, rect.xy + rect.zw - half_texel);
  return textureSampleCompareLevel(shadow_map, shadow_sampler, uv, u32(local_shadows.info.z), place.clip.z / place.clip.w);
}
""";

    /// <summary>
    /// <c>soft_local_shadow</c>, how much of a light's lamp a surface sees. Expects what <see cref="Wesl"/> expects, <c>shadow_nearest</c>,
    /// and the soft shadow functions of <c>icicle_view</c>.
    /// </summary>
    internal const string SoftWesl = """
fn soft_local_shadow(gl: GpuLight, kind: u32, world_pos: vec3f, normal: vec3f, dir: vec3f, dist: f32) -> f32 {
  let place = local_place(gl, kind, world_pos, normal, dir, dist);
  if (place.count == 0u) { return 1.0; }
  let tile = local_shadows.tiles[place.tile];
  if (tile.softness == 0.0) { return local_shadow(gl, kind, world_pos, normal, dir, dist); }
  let size = 1.0 / local_shadows.info.y;
  let at = atlas_uv(place.tile, place.clip) * size;
  let z = place.clip.z / place.clip.w;
  // Depth changes evenly over the map across a flat surface: two more points on it tell how much.
  let n = normalize(normal);
  let t = normalize(cross(n, select(vec3f(1.0, 0.0, 0.0), vec3f(0.0, 1.0, 0.0), abs(n.x) > 0.5))) * 0.02 * place.clip.w;
  let c1 = tile.clip_from_world * vec4f(place.world + t, 1.0);
  let c2 = tile.clip_from_world * vec4f(place.world + cross(n, t), 1.0);
  let d1 = vec3f(atlas_uv(place.tile, c1) * size - at, c1.z / c1.w - z);
  let d2 = vec3f(atlas_uv(place.tile, c2) * size - at, c2.z / c2.w - z);
  let area = d1.x * d2.y - d1.y * d2.x;
  let slope = select(vec2f(0.0), vec2f(d1.z * d2.y - d1.y * d2.z, d1.x * d2.z - d1.z * d2.x) / area, abs(area) > 1e-4 && c1.w > 0.0 && c2.w > 0.0);
  let low = tile.atlas_rect.xy * size;
  let blur = tile.softness / ((z + tile.depth_shift) * place.clip.w * place.width);
  return lamp_shadow(shadow_map, shadow_sampler, shadow_nearest, ShadowPlace(at, z, u32(local_shadows.info.z), slope), blur, low, low + tile.atlas_rect.zw * size);
}
""";

    /// <summary>Returns the adaptive square atlas grid dimension (2, 4, or 8) for up to 64 tiles, or 0 when empty.</summary>
    private static int GridDim(int totalTiles) => totalTiles switch
    {
        <= 0 => 0,
        <= 4 => 2,
        <= 16 => 4,
        _ => 8,
    };

    /// <summary>Computes a Reversed-Z right-handed perspective clip-from-world matrix (near->1, far->0) for a SpotLight shadow tile.</summary>
    private static float[] SpotLightClipFromWorld(Vector3 position, Vector3 emitDirection, float range, float outerAngle)
    {
        var fovY = Math.Clamp(2.0 * outerAngle, 0.02, Math.PI - 0.02);
        var (near, far) = DepthRange(range);
        var fwd = NormalizeOr(emitDirection, -Vector3.UnitY);
        var upHint = MathF.Abs(fwd.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        return PerspectiveLookClipFromWorld(position, fwd, upHint, fovY, near, far);
    }

    /// <summary>
    /// Computes a Reversed-Z perspective clip-from-world matrix for one PointLight cube face (0:+X, 1:-X, 2:+Y, 3:-Y, 4:+Z, 5:-Z)
    /// that shows <paramref name="margin"/> texels past its edges. <c>local_shadow</c> widens the PointLight bias span by as much.
    /// </summary>
    private static float[] PointLightFaceClipFromWorld(Vector3 position, float range, int faceIndex, int tilePx, int margin)
    {
        var (fwd, upHint) = faceIndex switch
        {
            0 => (Vector3.UnitX, Vector3.UnitY),
            1 => (-Vector3.UnitX, Vector3.UnitY),
            2 => (Vector3.UnitY, Vector3.UnitZ),
            3 => (-Vector3.UnitY, -Vector3.UnitZ),
            4 => (Vector3.UnitZ, Vector3.UnitY),
            _ => (-Vector3.UnitZ, Vector3.UnitY),
        };
        var fovY = 2.0 * Math.Atan(1.0 + 2.0 * margin / Math.Max(4 * margin, tilePx));
        var (near, far) = DepthRange(range);
        return PerspectiveLookClipFromWorld(position, fwd, upHint, fovY, near, far);
    }

    private static (double Near, double Far) DepthRange(float range)
    {
        var near = Math.Clamp(range * 0.005, 0.02, 0.25);
        return (near, Math.Max((double)range, near + 0.1));
    }

    private static float[] PerspectiveLookClipFromWorld(
        Vector3 position,
        Vector3 forward,
        Vector3 upHint,
        double fovY,
        double near,
        double far)
    {
        var back = -forward;
        var right = NormalizeOr(Vector3.Cross(forward, upHint), Vector3.UnitX);
        var up = Vector3.Cross(back, right);

        var y = 1.0 / Math.Tan(fovY * 0.5);
        var pz = near / (far - near);
        var pw = (near * far) / (far - near);

        var tx = -((double)right.X * position.X + (double)right.Y * position.Y + (double)right.Z * position.Z);
        var ty = -((double)up.X * position.X + (double)up.Y * position.Y + (double)up.Z * position.Z);
        var tz = -((double)back.X * position.X + (double)back.Y * position.Y + (double)back.Z * position.Z);

        return
        [
            (float)(y * right.X), (float)(y * up.X), (float)(pz * back.X), -back.X,
            (float)(y * right.Y), (float)(y * up.Y), (float)(pz * back.Y), -back.Y,
            (float)(y * right.Z), (float)(y * up.Z), (float)(pz * back.Z), -back.Z,
            (float)(y * tx),      (float)(y * ty),   (float)(pz * tz + pw), (float)(-tz),
        ];
    }

    private static Vector3 NormalizeOr(Vector3 v, Vector3 fallback)
    {
        var len = v.Length();
        return len < 1e-6f ? fallback : v / len;
    }
}
