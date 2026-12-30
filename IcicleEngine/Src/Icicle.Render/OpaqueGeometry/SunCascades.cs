using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Render.ForwardPlus;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>How the sun casts shadows.</summary>
public sealed record SunShadowSettings
{
    /// <summary>How far from the camera shadows are drawn, in meters. Things this far towards the sun still cast them.</summary>
    public float Distance { get; init; } = 100f;
    /// <summary>How many squares the shadow is made of.</summary>
    public int Cascades { get; init; } = SunCascades.Most;
    /// <summary>How large the sun looks, in radians; 0 makes its shadows hard.</summary>
    public float SourceAngle { get; init; } = 0.0093f;
    /// <summary>Whether Views that can do it have <see cref="SunPages"/> in place of squares.</summary>
    public bool Virtual { get; init; }
}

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
    /// <param name="size">Texels along the side of a square.</param>
    public static SunCascades Fit(ReadOnlySpan<float> worldFromView, ReadOnlySpan<float> projection, Vector3 toSun, SunShadowSettings settings, int size)
    {
        var distance = settings.Distance;
        var viewFromClip = ViewMath.Invert(projection);
        var (nearCenter, nearHalf) = Section(viewFromClip, 1f);
        var (farCenter, farHalf) = Section(viewFromClip, 0f);
        var axis = farCenter - nearCenter;
        var depth = axis.Length();

        var (x, y, z) = Axes(toSun);
        var count = Math.Clamp(settings.Cascades, 1, Most);
        var all = new ShadowCascade[count];
        var records = new float[Words];
        records[24] = distance;
        records[27] = SoftShadows.TentOfDisk * MathF.Tan(settings.SourceAngle / 2f);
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

            if (i == 0)
            {
                first = (center, radius, deep);
                records[25] = radius;
                records[26] = deep;
            }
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

    /// <summary>
    /// Of a map that looks from the sun: to its right, up in it, and back to the sun. The map is turned by a slope of 1 : 2. The edges of
    /// buildings, upright or level, would else run almost along rows of texels, and their shadows show where they get from one to the next.
    /// </summary>
    internal static (Vector3 X, Vector3 Y, Vector3 Z) Axes(Vector3 toSun)
    {
        var z = Vector3.Normalize(toSun.LengthSquared() > 1e-12f ? toSun : Vector3.UnitY);
        var level = Vector3.Normalize(Vector3.Cross(MathF.Abs(z.Y) > 0.99f ? Vector3.UnitX : Vector3.UnitY, z));
        var x = Vector3.Normalize(2f * level + Vector3.Cross(z, level));
        return (x, Vector3.Cross(z, x), z);
    }

    /// <summary>Writes the <c>SunShadow</c> of the shader, without shadows if not <paramref name="cast"/>. Of pages the map is <paramref name="depth"/> meters deep.</summary>
    internal void Pack(Span<float> into, bool cast, float? depth = null)
    {
        _records.CopyTo(into);
        if (!cast) into[24] = 0f;
        if (depth is { } meters) into[26] = meters;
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
  // Half the width and the depth of the first square in meters.
  half_width: f32,
  depth: f32,
  // How much wider the blur of a shadow gets with each meter to what casts it, 0 for hard shadows.
  softness: f32,
}

// Where a point is in each of the squares, and how far within it.
struct SunPlaces {
  x: vec4f,
  y: vec4f,
  z: vec4f,
  within: vec4f,
}

fn sun_places(view: View, world: vec3f, n: vec3f) -> SunPlaces {
  let s = view.shadow;
  let at = view.light_clip_from_world * vec4f(world, 1.0);
  let outward = view.light_clip_from_world * vec4f(n, 0.0);
  let x = (at.x + outward.x * s.normal_offset) * s.scale + s.offset_x;
  let y = (at.y + outward.y * s.normal_offset) * s.scale + s.offset_y;
  let z = (at.z + outward.z * s.normal_offset) * s.depth_scale + s.depth_offset;
  return SunPlaces(x, y, z, select(vec4f(0.0), 1.0 - max(abs(x), abs(y)), (z >= vec4f(0.0)) & (z <= vec4f(1.0))));
}

// How much of a shadow is left at a point: 1 near the camera, 0 at the shadow distance.
fn sun_shadow_strength(view: View, world: vec3f) -> f32 {
  let depth = -(view.view_from_world * vec4f(world, 1.0)).z;
  if (depth >= view.shadow.distance) { return 0.0; }
  return min((view.shadow.distance - depth) / ({{Fade}} * view.shadow.distance), 1.0);
}

// How much of the sun reaches a point, with hard shadows.
fn cascade_shadow(
  view: View,
  map: texture_depth_2d_array,
  compare: sampler_comparison,
  world: vec3f,
  n: vec3f,
) -> f32 {
  let strength = sun_shadow_strength(view, world);
  if (strength == 0.0) { return 1.0; }
  let p = sun_places(view, world, n);
  var lit = 0.0;
  var rest = 1.0;
  for (var i = 0u; i < {{Most}}u && rest > 0.0; i++) {
    if (p.within[i] <= 0.0) { continue; }
    let share = rest * min(p.within[i] / {{Fade}}, 1.0);
    lit += share * textureSampleCompareLevel(map, compare, vec2f(p.x[i], p.y[i]) * vec2f(0.5, -0.5) + 0.5, i, p.z[i]);
    rest -= share;
  }
  return mix(1.0, lit + rest, strength);
}

fn square_after(p: SunPlaces, i: u32) -> u32 {
  var next = i + 1u;
  while (next < {{Most}}u && p.within[next] <= 0.0) { next += 1u; }
  return next;
}

// How much of the sun's disk a surface sees. A blur that is wide for the texels of one square is narrow for those of the next.
fn soft_cascade_shadow(
  view: View,
  map: texture_depth_2d_array,
  compare: sampler_comparison,
  nearest: sampler,
  world: vec3f,
  n: vec3f,
) -> f32 {
  let s = view.shadow;
  let outward = view.light_clip_from_world * vec4f(n, 0.0);
  // Of what faces away from the sun nothing shows.
  if (s.softness == 0.0 || outward.z <= 0.0) { return cascade_shadow(view, map, compare, world, n); }
  let strength = sun_shadow_strength(view, world);
  if (strength == 0.0) { return 1.0; }
  let own = sun_places(view, world, n);
  let fine = square_after(own, 0xffffffffu);
  if (fine >= {{Most}}u) { return 1.0; }
  // The same place in all squares: an offset by the size of their own texels would move the edges of shadows apart.
  let coarser = min(square_after(own, fine), {{Most - 1}}u);
  let offset = mix(s.normal_offset[coarser], s.normal_offset[fine], min(own.within[fine] / {{Fade}}, 1.0));
  var p = sun_places(view, world + n * offset, vec3f(0.0));
  let size = f32(textureDimensions(map).x);
  // The search looks at whole texels around the point.
  p.within -= 2.0 * search_reach / size;
  let first = square_after(p, 0xffffffffu);
  if (first >= {{Most}}u) { return 1.0; }

  let tilt = -outward.xy * s.half_width * s.half_width / (max(outward.z * s.depth, 0.1) * s.depth) * vec2f(2.0, -2.0) / size;
  // In texels of the squares, and what a texel of each adds to the depth of the surface.
  let u = (p.x * 0.5 + 0.5) * size;
  let v = (0.5 - p.y * 0.5) * size;
  let slope_u = tilt.x * s.depth_scale / s.scale;
  let slope_v = tilt.y * s.depth_scale / s.scale;

  // Of a texel in each square, and the radius of the blur, in meters.
  let widths = 2.0 * s.half_width / (s.scale * size);
  var blur = 0.0;
  var last_blur = 0.0;
  var rest = 1.0;
  for (var i = first; i < {{Most}}u; i = square_after(p, i)) {
    let blur_of_depth = s.softness * s.depth / s.depth_scale[i];
    let found = find_blockers(map, nearest, ShadowPlace(vec2f(u[i], v[i]), p.z[i], i, vec2f(slope_u[i], slope_v[i])), blur_of_depth / widths[i]);
    if (found.any) { last_blur = found.nearer * blur_of_depth; }
    // What finer texels show may be too thin for these.
    if (last_blur == 0.0) { continue; }
    // Everything that matters to a narrow blur is within what was searched. To a wider one more may, further out: look at larger texels.
    let share = rest * saturate(2.0 * (narrowest_blur - last_blur / widths[i])) * min(p.within[i] / {{Fade}}, 1.0);
    blur += share * last_blur;
    rest -= share;
    if (rest <= 0.0) {
      if (found.all) { return 1.0 - strength; }
      break;
    }
  }
  if (last_blur == 0.0) { return 1.0; }
  blur += rest * last_blur;

  var i = first;
  var next = square_after(p, i);
  // Towards the border of a square the blur widens until the next one takes over.
  let leaving = 1.0 - min(p.within[i] / {{Fade}}, 1.0);
  var radius = blur / widths[i];
  if (next < {{Most}}u) { radius = max(radius, narrowest_blur * mix(1.0, widths[next] / widths[i], leaving)); }
  // From where a blur is too wide for this square to where it is all left to the next one.
  var until = select(0.0, max(narrowest_blur * widths[next] / widths[i], widest_blur + 0.5), next < {{Most}}u);
  while (next < {{Most}}u && radius >= until) {
    radius *= widths[i] / widths[next];
    i = next;
    next = square_after(p, i);
    until = select(0.0, max(narrowest_blur * widths[next] / widths[i], widest_blur + 0.5), next < {{Most}}u);
  }
  // Nothing finds what a wider blur would need.
  if (next >= {{Most}}u) { radius = min(radius, search_reach); }
  var lit = blurred_shadow(map, compare, ShadowPlace(vec2f(u[i], v[i]), p.z[i], i, vec2f(slope_u[i], slope_v[i])), clamp(radius, narrowest_blur, widest_blur));
  // At its border a square has given way to the next one, however narrow the blur is.
  let over = max(saturate((radius - widest_blur) / (until - widest_blur)), select(0.0, saturate(4.0 * leaving - 3.0), i == first));
  if (next < {{Most}}u && over > 0.0) {
    lit = mix(lit, blurred_shadow(map, compare, ShadowPlace(vec2f(u[next], v[next]), p.z[next], next, vec2f(slope_u[next], slope_v[next])), max(radius * widths[i] / widths[next], narrowest_blur)), over);
  }
  return mix(1.0, lit, strength);
}
""");
}
