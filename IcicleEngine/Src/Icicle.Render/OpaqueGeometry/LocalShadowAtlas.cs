using System.Numerics;
using Icicle.Gpu;
using Icicle.Render.Extract;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>
/// Layer 1 of the shadow map array: a square grid of tiles, 6 per shadow-casting PointLight (one per cube face) and 1
/// per SpotLight. Owns the tile budget, the grid and per-tile Reversed-Z matrices, the <c>LocalShadowUniforms</c> block,
/// and the WGSL that samples a tile with its bias.
/// </summary>
public static class LocalShadowAtlas
{
    public const int MaxTiles = 64;
    private const int HeaderFloats = 4;
    private const int TileFloats = 20;
    public const int UniformBytes = (HeaderFloats + MaxTiles * TileFloats) * sizeof(float);

    /// <summary>A light that casts shadows; <c>Light</c> is its index in the light buffer.</summary>
    public readonly record struct Request(
        int Light,
        uint Kind,
        Vector3 Position,
        Vector3 Direction,
        float Range,
        float OuterAngle,
        float ShadowBias);

    /// <summary>One atlas tile of caster <c>Caster</c> (its index in the caster list): its pixel rect in layer 1 and the clip-from-world matrix it renders with.</summary>
    public readonly record struct Tile(int Index, int Caster, uint X, uint Y, uint Size, float[] ClipFromWorld);

    private sealed class EmptyBlock(IGpuBuffer buffer) : IDisposable
    {
        public IGpuBuffer Buffer { get; } = buffer;

        public void Dispose()
        {
            Buffer.Destroy();
            Buffer.Dispose();
        }
    }

    /// <summary>
    /// Tile budget. In order, a PointLight request takes the next 6 tiles and a SpotLight request the next 1 while they
    /// fit in <see cref="MaxTiles"/>; one that no longer fits gets none and a later, smaller one may still fit. Other kinds
    /// get none. Writes each granted light's shadow slot (first tile + 1) to <c>slots[request.Light]</c>, leaving the others
    /// untouched, and returns the granted casters in order.
    /// </summary>
    public static List<LocalShadowCaster> Allocate(ReadOnlySpan<Request> requests, Span<uint> slots)
    {
        var casters = new List<LocalShadowCaster>();
        var nextTile = 0;
        foreach (var r in requests)
        {
            if (r.Kind != LightingComponents.KindPoint && r.Kind != LightingComponents.KindSpot) continue;
            var needed = r.Kind == LightingComponents.KindPoint ? 6 : 1;
            if (nextTile + needed > MaxTiles) continue;
            var tileBase = nextTile;
            nextTile += needed;
            slots[r.Light] = (uint)(tileBase + 1);
            casters.Add(new LocalShadowCaster(r.Kind, r.Position, r.Direction, r.Range, r.OuterAngle, r.ShadowBias, tileBase, needed));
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
    public static int Layout(IReadOnlyList<LocalShadowCaster> casters, int atlasSize, Span<float> uniforms, List<Tile> tiles)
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
        block[2] = 1f;
        block[3] = 1f / tilePx;

        for (var ci = 0; ci < casters.Count; ci++)
        {
            var caster = casters[ci];
            if (caster.TileBase >= MaxTiles) continue;
            var faces = Math.Min(caster.TileCount, MaxTiles - caster.TileBase);
            for (var f = 0; f < faces; f++)
            {
                var tileIdx = caster.TileBase + f;
                var tx = (uint)((tileIdx % gridDim) * tilePx);
                var ty = (uint)((tileIdx / gridDim) * tilePx);
                var mat = caster.Kind == LightingComponents.KindPoint
                    ? PointLightFaceClipFromWorld(caster.Position, caster.Range, f, tilePx)
                    : SpotLightClipFromWorld(caster.Position, caster.Direction, caster.Range, caster.OuterAngle);

                var uAt = HeaderFloats + tileIdx * TileFloats;
                mat.CopyTo(block.Slice(uAt, 16));
                block[uAt + 16] = tx * invAtlas;
                block[uAt + 17] = ty * invAtlas;
                block[uAt + 18] = uSize;
                block[uAt + 19] = uSize;
                tiles.Add(new Tile(tileIdx, ci, tx, ty, (uint)tilePx, mat));
            }
        }
        return totalTiles;
    }

    /// <summary>This session's all-zero uniform block, bound when a frame renders no local shadows.</summary>
    public static IGpuBuffer EmptyUniforms(GpuSession session) => session.Shared(static s =>
    {
        var buffer = s.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.localShadows.dummy",
            Size = UniformBytes,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        s.Device.Queue.WriteBuffer(buffer, 0, new byte[UniformBytes]);
        return new EmptyBlock(buffer);
    }).Buffer;

    /// <summary>
    /// <c>icicle_draw</c> lib fragment: the uniform block structs and <c>local_shadow</c>, which biases the shaded point,
    /// picks the tile (the cube face for a PointLight) and compares against layer 1. Expects the lib's <c>GpuLight</c>,
    /// <c>shadow_map</c>, <c>shadow_sampler</c> and <c>local_shadows</c>.
    /// </summary>
    internal static readonly string Wesl = $$"""
struct LocalShadowTile {
  clip_from_world: mat4x4f,
  atlas_rect: vec4f,
}

struct LocalShadowUniforms {
  info: vec4f,
  tiles: array<LocalShadowTile, {{MaxTiles}}>,
}

fn local_shadow(gl: GpuLight, kind: u32, world_pos: vec3f, normal: vec3f, dir: vec3f, dist: f32) -> f32 {
  let shadow_slot = bitcast<u32>(gl.spot_outer.y);
  if (shadow_slot == 0u) { return 1.0; }
  let n_len_sq = dot(normal, normal);
  let n = select(dir, normal * inverseSqrt(max(n_len_sq, 1e-12)), n_len_sq > 1e-12);
  let bias_dir = select(dir, n, dot(n, dir) > 0.0);
  let base_span = select(2.0, gl.spot_outer.w, gl.spot_outer.w > 0.0);
  let span_scale = select(base_span, base_span * (1.0 + 2.0 * local_shadows.info.w), kind == light_point);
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
  if (tile_idx < tile_count && tile_idx < {{MaxTiles}}u) {
    let tile = local_shadows.tiles[tile_idx];
    let clip = tile.clip_from_world * vec4f(biased_pos, 1.0);
    if (clip.w > 0.0) {
      let ndc = clip.xyz / clip.w;
      let tile_uv = ndc.xy * vec2f(0.5, -0.5) + 0.5;
      if (all(tile_uv >= vec2f(0.0)) && all(tile_uv <= vec2f(1.0)) && ndc.z > 0.0 && ndc.z <= 1.0) {
        let half_texel = 0.5 * local_shadows.info.y;
        let rect = tile.atlas_rect;
        let uv = clamp(rect.xy + tile_uv * rect.zw, rect.xy + half_texel, rect.xy + rect.zw - half_texel);
        return textureSampleCompareLevel(shadow_map, shadow_sampler, uv, 1, ndc.z);
      }
    }
  }
  return 1.0;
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
        var near = Math.Clamp(range * 0.005, 0.02, 0.25);
        var far = Math.Max((double)range, near + 0.1);
        var fwd = NormalizeOr(emitDirection, -Vector3.UnitY);
        var upHint = MathF.Abs(fwd.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        return PerspectiveLookClipFromWorld(position, fwd, upHint, fovY, near, far);
    }

    /// <summary>
    /// Computes a Reversed-Z perspective clip-from-world matrix for one PointLight cube face (0:+X, 1:-X, 2:+Y, 3:-Y, 4:+Z, 5:-Z)
    /// with 1-texel border expansion. <c>local_shadow</c> widens the PointLight bias span by the same <c>1 + 2 / tilePx</c>.
    /// </summary>
    private static float[] PointLightFaceClipFromWorld(Vector3 position, float range, int faceIndex, int tilePx)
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
        var fovY = 2.0 * Math.Atan(1.0 + 2.0 / Math.Max(4, tilePx));
        var near = Math.Clamp(range * 0.005, 0.02, 0.25);
        var far = Math.Max((double)range, near + 0.1);
        return PerspectiveLookClipFromWorld(position, fwd, upHint, fovY, near, far);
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
