using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Render.ForwardPlus;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>One square of the sun's shadow: its orthographic reversed-Z clip-from-world matrix, the planes around it and how many meters a texel is wide.</summary>
public sealed record ShadowCascade(float[] ClipFromWorld, float[] Planes, float Texel);

/// <summary>
/// The sun's shadow of a View: up to <see cref="Most"/> squares of the same number of texels, each around a slice of what the camera
/// sees and coarser than the one before. They look along the same axes, so the shader finds a point in all of them from its place in the
/// first. Moving or turning the camera moves a square by whole texels only, which keeps the edges of shadows still.
/// </summary>
public sealed class SunCascades
{
    public const int Most = 4;

    /// <summary>Each slice is this many times as deep as the one before it.</summary>
    private const float Growth = 3f;

    /// <summary>The outer part of a square in which it gives way to the next one; slices end before it. Also the last part of the shadow distance, in which shadows fade out.</summary>
    private const float Fade = 0.1f;

    internal const int Words = 7 * 4;

    private readonly float[] _records;

    /// <summary>From the finest to the coarsest.</summary>
    public IReadOnlyList<ShadowCascade> All { get; }

    private SunCascades(ShadowCascade[] all, float[] records) => (All, _records) = (all, records);

    /// <param name="worldFromView">Row-major 3x4.</param>
    /// <param name="projection">Column-major, without jitter.</param>
    /// <param name="distance">How far from the camera the last slice ends, in meters. Things this far towards the sun still cast shadows.</param>
    /// <param name="size">Texels along the side of a square.</param>
    public static SunCascades Fit(ReadOnlySpan<float> worldFromView, ReadOnlySpan<float> projection, Vector3 toSun, float distance, int count, int size)
    {
        var viewFromClip = ViewMath.Invert(projection);
        var (nearCenter, nearHalf) = Section(viewFromClip, 1f);
        var (farCenter, farHalf) = Section(viewFromClip, 0f);
        var axis = farCenter - nearCenter;
        var depth = axis.Length();

        var z = Vector3.Normalize(toSun.LengthSquared() > 1e-12f ? toSun : Vector3.UnitY);
        var x = Vector3.Normalize(Vector3.Cross(MathF.Abs(z.Y) > 0.99f ? Vector3.UnitX : Vector3.UnitY, z));
        var y = Vector3.Cross(z, x);

        count = Math.Clamp(count, 1, Most);
        var all = new ShadowCascade[count];
        var records = new float[Words];
        records[24] = distance;
        records.AsSpan(4, Most).Fill(2f);
        var first = default((Vector3 Center, float Radius, float Depth));
        var from = 0f;
        for (var i = 0; i < count; i++)
        {
            var to = MathF.Min(1f, distance * ((MathF.Pow(Growth, i + 1) - 1f) / (MathF.Pow(Growth, count) - 1f)) / depth);
            var (at, reach) = SphereAround(nearCenter, nearHalf, farCenter, farHalf, from, to);
            from = to;
            // Rounded up, so that noise in the projection does not change the size of a texel.
            var radius = MathF.Ceiling(MathF.Max(reach, 0.01f) / (1f - Fade) * 64f) / 64f;
            var texel = 2f * radius / size;
            var world = new Vector3(
                worldFromView[0] * at.X + worldFromView[1] * at.Y + worldFromView[2] * at.Z + worldFromView[3],
                worldFromView[4] * at.X + worldFromView[5] * at.Y + worldFromView[6] * at.Z + worldFromView[7],
                worldFromView[8] * at.X + worldFromView[9] * at.Y + worldFromView[10] * at.Z + worldFromView[11]);
            var center = new Vector3(Snap(Vector3.Dot(x, world), texel), Snap(Vector3.Dot(y, world), texel), Vector3.Dot(z, world));
            var deep = 2f * radius + distance;
            float[] clipFromWorld =
            [
                x.X / radius, y.X / radius, z.X / deep, 0f,
                x.Y / radius, y.Y / radius, z.Y / deep, 0f,
                x.Z / radius, y.Z / radius, z.Z / deep, 0f,
                -center.X / radius, -center.Y / radius, (radius - center.Z) / deep, 1f,
            ];
            all[i] = new ShadowCascade(clipFromWorld, ViewMath.FrustumPlanes(clipFromWorld), texel);

            if (i == 0) first = (center, radius, deep);
            records[i] = first.Radius / radius;
            records[4 + i] = (first.Center.X - center.X) / radius;
            records[8 + i] = (first.Center.Y - center.Y) / radius;
            records[12 + i] = first.Depth / deep;
            // A texel towards the sun, which is nearer to 1.
            records[16 + i] = (first.Center.Z - first.Radius - center.Z + radius + texel) / deep;
            records[20 + i] = 1.5f * texel;
        }
        return new SunCascades(all, records);
    }

    /// <summary>Writes the <c>SunShadow</c> of the shader, without shadows if not <paramref name="cast"/>.</summary>
    internal void Pack(Span<float> into, bool cast)
    {
        _records.CopyTo(into);
        if (!cast) into[24] = 0f;
    }

    private static float Snap(float at, float texel) => (float)(Math.Floor((double)at / texel) * texel);

    /// <summary>The middle of the frustum's cross-section at a clip-space depth, and how far its corners are from it.</summary>
    private static (Vector3 Center, float Half) Section(float[] viewFromClip, float depth)
    {
        Vector3 a = ViewMath.Project(viewFromClip, new(-1f, -1f, depth)), b = ViewMath.Project(viewFromClip, new(1f, 1f, depth));
        return ((a + b) / 2f, (b - a).Length() / 2f);
    }

    /// <summary>The smallest sphere around the part of a truncated pyramid between two shares of its height, which has its center on the axis.</summary>
    private static (Vector3 Center, float Radius) SphereAround(Vector3 near, float nearHalf, Vector3 far, float farHalf, float from, float to)
    {
        var (a, b) = (float.Lerp(nearHalf, farHalf, from), float.Lerp(nearHalf, farHalf, to));
        var (start, end) = (Vector3.Lerp(near, far, from), Vector3.Lerp(near, far, to));
        var length = Vector3.Distance(start, end);
        var along = length > 1e-6f ? Math.Clamp((length * length + b * b - a * a) / (2f * length), 0f, length) : 0f;
        return (Vector3.Lerp(start, end, length > 1e-6f ? along / length : 0f), MathF.Sqrt(b * b + (length - along) * (length - along)));
    }

    internal static readonly string Wesl = FormattableString.Invariant($$"""
// How a place in the first square turns into one in each of them, a component for each. One that is not used contains nothing.
struct SunShadow {
  scale: vec4f,
  offset_x: vec4f,
  offset_y: vec4f,
  depth_scale: vec4f,
  depth_offset: vec4f,
  normal_offset: vec4f,
  distance: f32,
}

// How much of the sun reaches a point.
fn cascade_shadow(
  view: View,
  map: texture_depth_2d_array,
  compare: sampler_comparison,
  world: vec3f,
  n: vec3f,
) -> f32 {
  let s = view.shadow;
  let depth = -(view.view_from_world * vec4f(world, 1.0)).z;
  if (depth >= s.distance) { return 1.0; }
  let at = view.light_clip_from_world * vec4f(world, 1.0);
  let outward = view.light_clip_from_world * vec4f(n, 0.0);
  let x = (at.x + outward.x * s.normal_offset) * s.scale + s.offset_x;
  let y = (at.y + outward.y * s.normal_offset) * s.scale + s.offset_y;
  let z = (at.z + outward.z * s.normal_offset) * s.depth_scale + s.depth_offset;
  let within = select(vec4f(0.0), 1.0 - max(abs(x), abs(y)), z >= vec4f(0.0) & z <= vec4f(1.0));
  var lit = 0.0;
  var rest = 1.0;
  for (var i = 0u; i < {{Most}}u && rest > 0.0; i++) {
    if (within[i] <= 0.0) { continue; }
    let share = rest * min(within[i] / {{Fade}}, 1.0);
    lit += share * textureSampleCompareLevel(map, compare, vec2f(x[i], y[i]) * vec2f(0.5, -0.5) + 0.5, i, z[i]);
    rest -= share;
  }
  return mix(1.0, lit + rest, min((s.distance - depth) / ({{Fade}} * s.distance), 1.0));
}
""");
}
