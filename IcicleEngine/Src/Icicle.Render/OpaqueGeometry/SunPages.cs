using System.Numerics;
using Icicle.Render.Extract;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>
/// The sun's shadow of a View as one huge map of which only the pages exist that something on screen looks at. It has <see cref="Levels"/>
/// levels, each with texels twice as large as those of the one before, and a level has <see cref="Grid"/> x <see cref="Grid"/> pages
/// around the camera. A pixel uses the level whose texels are about as large as it is itself, however far away that is.
/// The grid does not follow the camera, so what a page holds stays right while the camera moves: <see cref="VirtualShadow"/> keeps it.
/// </summary>
public sealed class SunPages
{
    public const int Levels = 12;
    public const int Grid = 32;

    /// <summary>Texels along a side of a page, and the part of them on each side that repeats what the next page has, for filters that reach over the edge.</summary>
    public const int PageTexels = 128;
    public const int Border = 10;
    public const int Inner = PageTexels - 2 * Border;

    /// <summary>How wide a texel of the finest level is, in meters.</summary>
    public const float FinestTexel = 1f / 1024f;

    /// <summary>Layers of the shadow map that hold pages.</summary>
    public const int Layers = 4;

    public const int Words = 8;

    /// <summary>The link condition of shaders that can look shadows up in pages. Without it they always expect squares.</summary>
    public const string Condition = "icicle_sun_pages";

    private const float PageMeters = Inner * FinestTexel;
    private const float CoarsestMeters = PageMeters * (1 << (Levels - 1));

    /// <summary>Texels are at least this part of a pixel wide, and less than twice as much.</summary>
    private const float LeastTexel = 0.7f;

    /// <summary>The share of the texels that a View full of surfaces that face it may have pixels. More would leave too little room for all others.</summary>
    private const float MostShare = 0.17f;

    /// <summary>From the light, in meters: where the grid starts, and the middle of the depths around the camera.</summary>
    private readonly Vector3 _middle;
    private readonly float[] _words = new float[Words];

    public Vector3 ToSun { get; }
    public float Distance { get; }
    public float SourceAngle { get; }

    /// <summary>Column-major. X and Y count pages of the finest level, Y downwards as in a texture; Z is the reversed depth from 0 to 1.</summary>
    public float[] ClipFromWorld { get; }

    /// <summary>How deep the pages are, in meters.</summary>
    public float Depth => 6f * Distance;

    private SunPages(Vector3 middle, Vector3 toSun, SunShadowSettings settings, float[] clipFromWorld) =>
        (_middle, ToSun, Distance, SourceAngle, ClipFromWorld) = (middle, toSun, settings.Distance, settings.SourceAngle, clipFromWorld);

    /// <summary>Whether what the pages of <paramref name="before"/> hold is what these would.</summary>
    public bool HasGridOf(SunPages before) => ClipFromWorld.AsSpan().SequenceEqual(before.ClipFromWorld);

    /// <summary>The pages of a View. They have the grid of <paramref name="before"/> as long as the camera is not far from its middle.</summary>
    /// <param name="tiles">Pages along a side of a layer of the shadow map.</param>
    public static SunPages Place(CameraView view, Vector3 toSun, SunShadowSettings settings, int tiles, SunPages? before)
    {
        var (x, y, z) = SunCascades.Axes(toSun);
        var eye = new Vector3(view.Transform[3], view.Transform[7], view.Transform[11]);
        var from = new Vector3(Vector3.Dot(x, eye), Vector3.Dot(y, eye), Vector3.Dot(z, eye));
        var middle = before is not null && before.ToSun == toSun && before.Distance == settings.Distance &&
                     MathF.Max(MathF.Abs(from.X - before._middle.X), MathF.Abs(from.Y - before._middle.Y)) < CoarsestMeters &&
                     MathF.Abs(from.Z - before._middle.Z) < 1.5f * settings.Distance
            ? before._middle
            : new Vector3(MathF.Round(from.X / CoarsestMeters) * CoarsestMeters, MathF.Round(from.Y / CoarsestMeters) * CoarsestMeters, from.Z);
        // Things as far towards the sun as shadows are drawn cast them, from wherever around the middle the camera is.
        var depth = 6f * settings.Distance;
        float[] clipFromWorld =
        [
            x.X / PageMeters, -y.X / PageMeters, z.X / depth, 0f,
            x.Y / PageMeters, -y.Y / PageMeters, z.Y / depth, 0f,
            x.Z / PageMeters, -y.Z / PageMeters, z.Z / depth, 0f,
            -middle.X / PageMeters, middle.Y / PageMeters, (2.5f * settings.Distance - middle.Z) / depth, 1f,
        ];
        var pages = new SunPages(middle, toSun, settings, clipFromWorld);

        // As for textures, what counts are the pixels of the picture that comes out of the upscaler.
        var (width, height) = OpaqueGeometry.ViewSizeOf(view);
        var scale = view.Upscaling?.RenderScale ?? 1f;
        var room = Layers * (float)tiles * tiles * Inner * Inner;
        var share = width * (float)height / (scale * scale) / room;
        var pixel = LeastTexel * 2f * scale / (view.Projection[5] * height) / FinestTexel * MathF.Max(1f, MathF.Sqrt(share / MostShare));
        var parallel = MathF.Abs(view.Projection[11]) < 0.5f;
        pages._words[0] = (from.X - middle.X) / PageMeters;
        pages._words[1] = (middle.Y - from.Y) / PageMeters;
        pages._words[2] = parallel ? 0f : pixel;
        pages._words[3] = parallel ? pixel : 0f;
        pages._words[4] = BitConverter.Int32BitsToSingle(tiles);
        return pages;
    }

    /// <summary>Writes the <c>SunPages</c> of the shader.</summary>
    public void Pack(Span<float> into) => _words.CopyTo(into);

    internal static readonly string Wesl = FormattableString.Invariant($$"""
struct SunPages {
  // Where the camera is, in pages of the finest level.
  eye: vec2f,
  // How wide texels are to be for each meter that a pixel is away, and besides that, in those of the finest level.
  pixel_per_meter: f32,
  pixel: f32,
  // Pages along a side of a layer of the map, 0 when the sun's shadow is made of squares.
  tiles: u32,
}

const page_levels = {{Levels}}u;
const page_grid = {{Grid}};
const page_texels = {{PageTexels}}.0;
const page_border = {{Border}}.0;
const page_inner = {{Inner}}.0;
const finest_texel = {{FinestTexel}};

// The level whose texels are as wide as they are to be at a point `depth` meters in front of the camera, which is between two of them. Levels
// whose pages do not reach that far from the camera do not count; where none does, it is past the last one.
fn page_level(v: SunPages, at: vec2f, depth: f32) -> f32 {
  let away = abs(at - v.eye);
  let width = clamp(v.pixel_per_meter * depth + v.pixel, 1.0, {{1 << (Levels - 1)}}.0);
  return log2(max(width, max(away.x, away.y) / {{Grid / 2 - 1}}.0));
}

// Of a point in pages of the finest level.
fn page_at(at: vec2f, level: u32) -> vec2i {
  return vec2i(floor(at * exp2(-f32(level))));
}

// Where the table of pages has one: its place in the map + 1, 0 if it has none, and the depth of what is nearest to the sun in it.
// Pages that far apart that they are not there at once share a place.
fn page_place(page: vec2i, level: u32) -> vec2i {
  return (page & vec2i(page_grid - 1)) + vec2i(0, page_grid * i32(level));
}

fn first_page(pages: texture_2d<u32>, at: vec2f, from_level: u32) -> u32 {
  var level = from_level;
  while (level < page_levels && textureLoad(pages, page_place(page_at(at, level), level), 0).r == 0u) { level += 1u; }
  return level;
}

// Where in the map a point is. It is looked up in the page of `near`, which is a few texels away at most. `slope` is per meter.
fn place_in_page(v: SunPages, pages: texture_2d<u32>, near: vec2f, at: vec3f, slope: vec2f, level: u32) -> ShadowPlace {
  let page = page_at(near, level);
  let entry = textureLoad(pages, page_place(page, level), 0).r;
  // Nothing is nearer to the sun than what is past the end of the map.
  if (entry == 0u) { return ShadowPlace(vec2f(page_texels / 2.0), 2.0, 0u, vec2f(0.0)); }
  let slot = entry - 1u;
  let in_layer = slot % (v.tiles * v.tiles);
  let tile = vec2f(vec2u(in_layer % v.tiles, in_layer / v.tiles));
  let inside = (at.xy * exp2(-f32(level)) - vec2f(page)) * page_inner + page_border;
  return ShadowPlace(tile * page_texels + inside, at.z, slot / (v.tiles * v.tiles), slope * finest_texel * exp2(f32(level)));
}

// `cascade_shadow` with pages, those of a level that is `coarser` by some than a pixel is.
fn page_shadow(view: View, map: texture_depth_2d_array, pages: texture_2d<u32>, compare: sampler_comparison, world: vec3f, n: vec3f, coarser: u32) -> f32 {
  let strength = sun_shadow_strength(view, world);
  if (strength == 0.0) { return 1.0; }
  let at = (view.light_clip_from_world * vec4f(world, 1.0)).xy;
  let depth = -(view.view_from_world * vec4f(world, 1.0)).z;
  let fit = page_level(view.pages, at, depth);
  if (fit > f32(page_levels - 1u)) { return 1.0; }
  let level = first_page(pages, at, min(u32(ceil(fit)) + coarser, page_levels - 1u));
  if (level >= page_levels) { return 1.0; }
  let moved = (view.light_clip_from_world * vec4f(world + n * (1.5 * finest_texel * exp2(f32(level))), 1.0)).xyz;
  let place = place_in_page(view.pages, pages, at, moved, vec2f(0.0), level);
  let lit = textureSampleCompareLevel(map, compare, place.at / f32(textureDimensions(map).x), place.layer, place.z);
  return mix(1.0, lit, strength);
}

// How wide the shadow of anything may be at a point: no wider than that of the highest thing in a page it is in, if that and its border
// reach that far around the point. A narrower blur then leads to a finer page, which may have lower things.
fn widest_page_blur(pages: texture_2d<u32>, at: vec2f, z: f32, blur_of_depth: f32, own: u32) -> f32 {
  var widest = (1.0 - z) * blur_of_depth;
  var last = page_levels;
  loop {
    let level = u32(clamp(ceil(log2(max(widest / (page_border * finest_texel), 1.0))), f32(own), f32(page_levels - 1u)));
    if (level >= last) { break; }
    last = level;
    let page = textureLoad(pages, page_place(page_at(at, level), level), 0);
    if (page.r == 0u) { break; }
    widest = min(widest, max(bitcast<f32>(page.g) - z, 0.0) * blur_of_depth);
  }
  return widest;
}

// The last part of a level, in which blurs get wider until its texels can give way to those of the next.
const page_fade = 0.3;

// `soft_cascade_shadow` with pages.
fn soft_page_shadow(
  view: View,
  map: texture_depth_2d_array,
  pages: texture_2d<u32>,
  compare: sampler_comparison,
  nearest: sampler,
  world: vec3f,
  n: vec3f,
) -> f32 {
  let strength = sun_shadow_strength(view, world);
  if (strength == 0.0) { return 1.0; }
  let s = view.shadow;
  let at = (view.light_clip_from_world * vec4f(world, 1.0)).xy;
  let depth = -(view.view_from_world * vec4f(world, 1.0)).z;
  let fit = page_level(view.pages, at, depth);
  let own = first_page(pages, at, u32(ceil(fit)));
  if (own >= page_levels) { return 1.0; }
  // How much of the level is left, and how much of it has given way to the next one.
  let left = saturate(f32(own) - fit);
  let leaving = 1.0 - min(left / page_fade, 1.0);
  let texel = finest_texel * exp2(f32(own));
  let moved = (view.light_clip_from_world * vec4f(world + n * (1.5 * texel * (1.0 + leaving)), 1.0)).xyz;
  let outward = (view.light_clip_from_world * vec4f(n, 0.0)).xyz * vec3f(page_inner * finest_texel, page_inner * finest_texel, s.depth);
  let slope = -outward.xy / (max(outward.z, 0.1) * s.depth);

  // The radius of the blur, in meters. What a level does not reach is looked for in every second one after it, the same ones for all pixels.
  let blur_of_depth = s.softness * s.depth;
  var blur = 0.0;
  var last_blur = 0.0;
  var rest = 1.0;
  var farthest = 0.0;
  var level = own;
  while (level < page_levels) {
    let width = finest_texel * exp2(f32(level));
    // What is nearer than that was in reach of a level before. To coarse texels it would be the surface itself.
    let known = select(0.0, 0.5 * width / blur_of_depth, level > own);
    var place = place_in_page(view.pages, pages, at, moved, slope, level);
    place.z += known;
    let found = find_blockers(map, nearest, place, blur_of_depth / width);
    if (found.any) { last_blur = (found.nearer + known) * blur_of_depth; }
    if (last_blur > 0.0) {
      var share = rest * saturate(2.0 * (narrowest_blur - last_blur / width));
      if (level == own) { share *= 1.0 - leaving; }
      if (level == own + 1u && (level & 1u) == 0u) { share *= 1.0 - left; }
      blur += share * last_blur;
      rest -= share;
      if (rest <= 0.0) {
        if (found.all) { return 1.0 - strength; }
        break;
      }
    }
    if (level == own) { farthest = widest_page_blur(pages, at, moved.z, blur_of_depth, own); }
    // Of the texels that were searched some are not much more than one away.
    if (width >= farthest) { break; }
    level += select(1u + (level & 1u), 1u, level == own);
  }
  if (last_blur == 0.0) { return 1.0; }
  blur = max(blur + rest * last_blur, narrowest_blur * texel * (1.0 + leaving));

  // The finest texels that the taps reach far enough with, and just before they do not, those of the next level too.
  level = own;
  var radius = blur / texel;
  while (radius > widest_blur && level + 1u < page_levels) {
    level += 1u;
    radius *= 0.5;
  }
  var lit = blurred_shadow(map, compare, place_over(view, pages, at, moved, slope, level, own, leaving), clamp(radius, narrowest_blur, widest_blur));
  let over = max(saturate(2.0 * (radius - widest_blur) + 1.0), select(0.0, saturate(4.0 * leaving - 3.0), level == own));
  if (over > 0.0 && level + 1u < page_levels) {
    lit = mix(lit, blurred_shadow(map, compare, place_over(view, pages, at, moved, slope, level + 1u, own, leaving), max(0.5 * radius, narrowest_blur)), over);
  }
  return mix(1.0, lit, strength);
}

// In a level coarser than the point's own the surface itself is off by as much as its texels are wide. What casts the shadow is much further away.
fn place_over(view: View, pages: texture_2d<u32>, at: vec2f, moved: vec3f, slope: vec2f, level: u32, own: u32, leaving: f32) -> ShadowPlace {
  var place = place_in_page(view.pages, pages, at, moved, slope, level);
  if (level > own) { place.z += 2.0 * finest_texel * exp2(f32(level)) * (1.0 - select(0.0, leaving, level == own + 1u)) / view.shadow.depth; }
  return place;
}

// How much of the sun reaches a point in the air, with hard shadows and coarser pages than surfaces have.
fn hard_sun_shadow(view: View, map: texture_depth_2d_array, pages: texture_2d<u32>, compare: sampler_comparison, world: vec3f, n: vec3f) -> f32 {
  @if({{Condition}}) if (view.pages.tiles > 0u) { return page_shadow(view, map, pages, compare, world, n, {{VirtualShadow.CoarserInAir}}u); }
  return cascade_shadow(view, map, compare, world, n);
}

// How much of the sun's disk a surface sees.
fn soft_sun_shadow(
  view: View,
  map: texture_depth_2d_array,
  pages: texture_2d<u32>,
  compare: sampler_comparison,
  nearest: sampler,
  world: vec3f,
  n: vec3f,
) -> f32 {
  @if({{Condition}}) if (view.pages.tiles > 0u) {
    // Of what faces away from the sun nothing shows.
    if (view.shadow.softness == 0.0 || (view.light_clip_from_world * vec4f(n, 0.0)).z <= 0.0) { return page_shadow(view, map, pages, compare, world, n, 0u); }
    return soft_page_shadow(view, map, pages, compare, nearest, world, n);
  }
  return soft_cascade_shadow(view, map, compare, nearest, world, n);
}
""");
}
