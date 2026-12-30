using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render;

/// <summary>What a light gives a point that nothing blocks. No light arrives where <see cref="Color"/> is zero.</summary>
public readonly record struct ArrivingLight(Vector3 Toward, float Distance, Vector3 Color)
{
    public bool Any => Color.X > 0f || Color.Y > 0f || Color.Z > 0f;
}

/// <summary>
/// One light that is on in the Scene, the same for drawing, DDGI and the lightmap bake.
/// Owns the clamps, the 64-byte GPU record and the falloff, once in WESL and once in C#.
/// </summary>
public readonly record struct SceneLight
{
    public const int RecordBytes = 64;

    /// <summary><c>icicle::light</c>: the light buffer and the falloff.</summary>
    public const string Wesl = """
import icicle::shading::{light_directional, light_spot};

struct GpuLight {
  pos_range: vec4f,
  dir_kind: vec4f,
  color_inner: vec4f,
  spot_outer: vec4f,
}

struct LightBuffer {
  count: u32,
  _pad0: u32,
  _pad1: u32,
  _pad2: u32,
  lights: array<GpuLight>,
}

struct ArrivingLight {
  toward: vec3f,
  distance: f32,
  color: vec3f,
}

fn light_kind(gl: GpuLight) -> u32 {
  return u32(gl.dir_kind.w + 0.5);
}

fn arriving(gl: GpuLight, p: vec3f) -> ArrivingLight {
  let kind = light_kind(gl);
  if (kind == light_directional) {
    return ArrivingLight(gl.dir_kind.xyz, 1e30, gl.color_inner.rgb);
  }
  let to_light = gl.pos_range.xyz - p;
  let dist_sq = dot(to_light, to_light);
  let range = max(gl.pos_range.w, 1e-4);
  if (dist_sq >= range * range) {
    return ArrivingLight(vec3f(0.0, 1.0, 0.0), 0.0, vec3f(0.0));
  }
  let dist = sqrt(dist_sq);
  let toward = to_light / max(dist, 1e-5);
  let ratio = dist / range;
  let ratio2 = ratio * ratio;
  let win = max(0.0, 1.0 - ratio2 * ratio2);
  var atten = (win * win) / (dist_sq + 0.01);
  if (kind == light_spot) {
    let cos_theta = dot(-toward, gl.dir_kind.xyz);
    let cos_outer = gl.spot_outer.x;
    let cos_inner = max(gl.color_inner.w, cos_outer + 1e-4);
    let cone = saturate((cos_theta - cos_outer) / (cos_inner - cos_outer));
    atten *= cone * cone;
  }
  return ArrivingLight(toward, dist, gl.color_inner.rgb * atten);
}
""";

    public ulong Entity { get; private init; }
    public uint Kind { get; private init; }
    public Vector3 Position { get; private init; }
    /// <summary>Toward a Directional Light; the way a Spot Light shines.</summary>
    public Vector3 Direction { get; private init; }
    /// <summary>Color times intensity.</summary>
    public Vector3 Color { get; private init; }
    public float Range { get; private init; }
    public float CosInner { get; private init; }
    public float CosOuter { get; private init; }
    public float OuterAngle { get; private init; }
    public bool CastShadows { get; private init; }
    /// <summary>How a Directional Light casts shadows; null leaves it to the renderer.</summary>
    public SunShadowSettings? SunShadow { get; private init; }
    /// <summary>The size of a Point or Spot Light's lamp, in meters; 0 makes its shadows hard.</summary>
    public float SourceRadius { get; private init; }
    public float ShadowBias { get; private init; }

    /// <summary>A light as from the sun, the same everywhere.</summary>
    /// <param name="toward">The direction from the Scene to the light; its length does not matter.</param>
    /// <param name="color">Its linear color times its intensity.</param>
    /// <param name="castShadows">Whether things throw shadows in it.</param>
    /// <param name="sunShadow">How it casts them; null leaves it to the renderer.</param>
    public static SceneLight Directional(Vector3 toward, Vector3 color, bool castShadows = true, SunShadowSettings? sunShadow = null, ulong entity = 0) => new()
    {
        Entity = entity,
        Kind = LightingComponents.KindDirectional,
        Direction = NormalizeOr(toward, Vector3.UnitY),
        Color = color,
        CosInner = 1f,
        CosOuter = 1f,
        CastShadows = castShadows,
        SunShadow = sunShadow,
    };

    public static SceneLight Point(Vector3 position, Vector3 color, float range, bool castShadows = false, float shadowBias = 0f, ulong entity = 0, float sourceRadius = 0f) => new()
    {
        Entity = entity,
        Kind = LightingComponents.KindPoint,
        Position = position,
        Direction = -Vector3.UnitY,
        Color = color,
        Range = range,
        CosInner = 1f,
        CosOuter = 1f,
        CastShadows = castShadows,
        ShadowBias = MathF.Max(0f, shadowBias),
        SourceRadius = MathF.Max(0f, sourceRadius),
    };

    public static SceneLight Spot(
        Vector3 position, Vector3 direction, Vector3 color, float range, float innerAngle, float outerAngle,
        bool castShadows = false, float shadowBias = 0f, ulong entity = 0, float sourceRadius = 0f)
    {
        var inner = MathF.Min(innerAngle, outerAngle);
        var outer = MathF.Max(outerAngle, inner + 1e-4f);
        return new()
        {
            Entity = entity,
            Kind = LightingComponents.KindSpot,
            Position = position,
            Direction = NormalizeOr(direction, -Vector3.UnitY),
            Color = color,
            Range = range,
            CosInner = MathF.Cos(inner),
            CosOuter = MathF.Cos(outer),
            OuterAngle = outer,
            CastShadows = castShadows,
            ShadowBias = MathF.Max(0f, shadowBias),
            SourceRadius = MathF.Max(0f, sourceRadius),
        };
    }

    /// <summary>The light at a point nothing blocks: <c>icicle::light::arriving</c> in C#.</summary>
    public ArrivingLight Arriving(Vector3 point)
    {
        if (Kind == LightingComponents.KindDirectional) return new(Direction, 1e30f, Color);
        var toLight = Position - point;
        var distSq = toLight.LengthSquared();
        var range = MathF.Max(Range, 1e-4f);
        if (distSq >= range * range) return new(Vector3.UnitY, 0f, Vector3.Zero);
        var dist = MathF.Sqrt(distSq);
        var toward = toLight / MathF.Max(dist, 1e-5f);
        var ratio = dist / range;
        var ratio2 = ratio * ratio;
        var win = MathF.Max(0f, 1f - ratio2 * ratio2);
        var atten = win * win / (distSq + 0.01f);
        if (Kind == LightingComponents.KindSpot)
        {
            var cosTheta = Vector3.Dot(-toward, Direction);
            var cosInner = MathF.Max(CosInner, CosOuter + 1e-4f);
            var cone = Math.Clamp((cosTheta - CosOuter) / (cosInner - CosOuter), 0f, 1f);
            atten *= cone * cone;
        }
        return new(toward, dist, Color * atten);
    }

    /// <summary>Writes the <c>GpuLight</c> record. <paramref name="shadowSlot"/> 0 means no shadow tiles.</summary>
    internal void Pack(Span<byte> record, uint shadowSlot)
    {
        var f32 = MemoryMarshal.Cast<byte, float>(record);
        f32[0] = Position.X;
        f32[1] = Position.Y;
        f32[2] = Position.Z;
        f32[3] = Range;
        f32[4] = Direction.X;
        f32[5] = Direction.Y;
        f32[6] = Direction.Z;
        f32[7] = Kind;
        f32[8] = Color.X;
        f32[9] = Color.Y;
        f32[10] = Color.Z;
        f32[11] = CosInner;
        f32[12] = CosOuter;
        f32[13] = BitConverter.UInt32BitsToSingle(shadowSlot);
        f32[14] = shadowSlot != 0u ? ShadowBias : 0f;
        f32[15] = shadowSlot != 0u ? LocalShadowAtlas.FrustumSpanScale(Kind, OuterAngle) : 0f;
    }

    private static Vector3 NormalizeOr(Vector3 v, Vector3 fallback)
    {
        var len = v.Length();
        return len < 1e-6f ? fallback : v / len;
    }
}
