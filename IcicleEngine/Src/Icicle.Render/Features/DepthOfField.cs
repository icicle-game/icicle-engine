using System.Globalization;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Features;

/// <summary>
/// <c>icicle.dof</c>: what is not at the focus distance blurs over its circle of confusion, that of a full-frame lens with the field of
/// view of the View. It works at half the size on two layers. The front holds what is most unsharp before the focus around a pixel, and also
/// spreads over the surfaces behind it. The back holds the rest and blurs only as far as it is itself unsharp, so nothing sharp leaks into it.
/// Shortcut: what writes no depth (particles, glass) blurs like the surface behind it, until such things are drawn in layers.
/// </summary>
public static class DepthOfField
{
    public const string FeatureId = "icicle.dof";

    /// <summary>The height of the film, in meters; with the field of view it gives the focal length.</summary>
    private const float FilmHeight = 0.024f;
    /// <summary>The widest blur to each side of a point, as a part of the height of the View.</summary>
    private const float MostOfHeight = 0.025f;
    private const uint TileSize = 8;

    private const string LensWgsl = """
// Radii of circles of confusion are in pixels of the half-size picture, below 0 before the focus.
struct Lens { at_zero: f32, per_depth: f32, most: f32, reach_tiles: f32 }
@group(0) @binding(0) var<uniform> lens: Lens;

fn confusion(depth: f32) -> f32 { return clamp(lens.at_zero + lens.per_depth * depth, -lens.most, lens.most); }

""";

    private static readonly ShaderSource HalveShader = Shader("halve", """
@group(0) @binding(1) var scene_color: texture_2d<f32>;
@group(0) @binding(2) var scene_depth: texture_depth_2d;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let last = vec2i(textureDimensions(scene_depth)) - 1;
  let first = vec2i(in.position.xy) * 2;
  var c: vec4f;
  for (var i = 0; i < 4; i += 1) { c[i] = confusion(textureLoad(scene_depth, min(first + vec2i(i & 1, i >> 1u), last), 0)); }
  // Before the focus one of the four stands for them, or a thin thing would get wider at some places than at others.
  // Behind it the widest does: next to a sharp edge the blur has to begin with the first pixel.
  var chosen = c.x;
  if (chosen > -0.5) { chosen = max(chosen, max(c.y, max(c.z, c.w))); }
  // Only pixels that are as unsharp as that one: a sharp edge must not color the blur next to it.
  var sum = vec4f(0.0);
  for (var i = 0; i < 4; i += 1) {
    let color = max(textureLoad(scene_color, min(first + vec2i(i & 1, i >> 1u), last), 0).rgb, vec3f(0.0));
    sum += vec4f(color, 1.0) * saturate(1.0 - abs(c[i] - chosen)) / (1.0 + dot(color, vec3f(0.2126, 0.7152, 0.0722)));
  }
  return vec4f(sum.rgb / sum.a, chosen);
}
""");

    private static readonly ShaderSource TilesShader = Shader("tiles", """
@group(0) @binding(1) var halved: texture_2d<f32>;

/** How far the most unsharp thing before the focus reaches out of each tile. */
@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let last = vec2i(textureDimensions(halved)) - 1;
  let first = vec2i(in.position.xy) * TILE;
  var near = 0.0;
  for (var y = 0; y < TILE; y += 1) {
    for (var x = 0; x < TILE; x += 1) { near = max(near, -textureLoad(halved, min(first + vec2i(x, y), last), 0).a); }
  }
  return vec4f(near);
}
""");

    private static readonly ShaderSource ReachShader = Shader("reach", """
@group(0) @binding(1) var tiles: texture_2d<f32>;

/** The widest blur from before the focus that comes into each tile, from it or from others. */
@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let last = vec2i(textureDimensions(tiles)) - 1;
  let px = vec2i(in.position.xy);
  let n = i32(lens.reach_tiles);
  var near = 0.0;
  for (var y = -n; y <= n; y += 1) {
    for (var x = -n; x <= n; x += 1) {
      let there = textureLoad(tiles, clamp(px + vec2i(x, y), vec2i(0), last), 0).r;
      let apart = max(vec2f(abs(vec2i(x, y)) - 1), vec2f(0.0)) * f32(TILE);
      if (there + 1.0 > length(apart)) { near = max(near, there); }
    }
  }
  return vec4f(near);
}
""");

    private const string LayersWgsl = """
struct Layers { @location(0) back: vec4f, @location(1) front: vec4f }

/** How much a point belongs to what is most unsharp before the focus around here. That is the front layer, all else is behind it. */
fn in_front(c: f32, widest: f32) -> f32 { return smoothstep(0.5, 1.0, -c) * smoothstep(0.6, 0.9, -c / max(widest, 0.5)); }

""";

    private static readonly ShaderSource FillShader = Shader("fill", """
@group(0) @binding(1) var halved: texture_2d<f32>;
@group(0) @binding(2) var reach: texture_2d<f32>;
""" + LayersWgsl + """

/** The mean around each pixel over the space between two samples of the gather: no small light falls through, nor a thin thing in front. */
@fragment fn fs(in: Fullscreen) -> Layers {
  let px = vec2i(in.position.xy);
  let own = textureLoad(halved, px, 0);
  let widest = textureLoad(reach, px / TILE, 0).r;
  let radius = abs(own.a);
  var back = vec4f(own.rgb, 1.0);
  var front = vec4f(own.rgb, 1.0) * in_front(own.a, widest);
  let last = vec2i(textureDimensions(halved)) - 1;
  for (var i = 0; i < 9 && max(radius, widest) >= 4.0; i += 1) {
    if (i == 4) { continue; }
    let way = vec2f(vec2i(i % 3, i / 3) - 1) * 0.1;
    if (radius >= 4.0) {
      let there = textureLoad(halved, clamp(px + vec2i(round(way * radius)), vec2i(0), last), 0);
      // Only what is as unsharp: the light of another surface spreads over another circle.
      back += vec4f(there.rgb, 1.0) * saturate(2.0 - abs(there.a - own.a));
    }
    if (widest >= 4.0) {
      let there = textureLoad(halved, clamp(px + vec2i(round(way * widest)), vec2i(0), last), 0);
      front += vec4f(there.rgb, 1.0) * in_front(there.a, widest);
    }
  }
  return Layers(vec4f(back.rgb / back.a, own.a), front / select(1.0, 9.0, widest >= 4.0));
}
""");

    private static readonly ShaderSource GatherShader = Shader("gather", """
@group(0) @binding(1) var back_points: texture_2d<f32>;
@group(0) @binding(2) var front_points: texture_2d<f32>;
@group(0) @binding(3) var reach: texture_2d<f32>;
@group(0) @binding(4) var lin_sampler: sampler;
""" + LayersWgsl + """

/** The light of a point spreads evenly over its circle. */
fn density(c: f32) -> f32 { return 1.0 / max(c * c, 0.5); }

@fragment fn fs(in: Fullscreen) -> Layers {
  let px = vec2i(in.position.xy);
  let widest = textureLoad(reach, px / TILE, 0).r;
  let last = vec2i(textureDimensions(back_points)) - 1;

  var front = vec4f(0.0);
  if (widest >= 0.5) {
    front = textureLoad(front_points, px, 0);
    let rings = clamp(i32(ceil(widest)), 1, 3);
    for (var ring = 1; ring <= rings; ring += 1) {
      let n = ring * 8;
      var way = first_way(ring, rings, widest);
      for (var i = 0; i < n; i += 1) {
        front += textureSampleLevel(front_points, lin_sampler, (in.position.xy + way) / vec2f(last + 1), 0.0);
        way = next_way(way, n);
      }
    }
    // Twice the part of the circle that is covered: something before the focus stays whole up to its edge and fades outside of it.
    front = vec4f(front.rgb / max(front.a, 1e-6), 1.0) * saturate(2.0 * front.a / f32(1 + 4 * rings * (rings + 1)));
  }

  // A pixel takes light from as far behind the front as it is itself unsharp. One of the front finds out what it covers.
  let own = textureLoad(back_points, px, 0);
  let radius = abs(own.a);
  var back = vec4f(0.0);
  if (radius >= 0.5 && front.a < 0.995) {
    let own_front = in_front(own.a, widest);
    back = vec4f(own.rgb, 1.0) * density(radius) * (1.0 - own_front);
    let rings = clamp(i32(ceil(radius)), 1, 3);
    for (var ring = 1; ring <= rings; ring += 1) {
      let n = ring * 8;
      var way = first_way(ring, rings, radius);
      for (var i = 0; i < n; i += 1) {
        let off = vec2i(round(way));
        way = next_way(way, n);
        let there = textureLoad(back_points, clamp(px + off, vec2i(0), last), 0);
        // What is sharp gives a pixel behind the front nothing.
        let spread = mix(min(radius, abs(there.a)), radius, own_front);
        back += vec4f(there.rgb, 1.0) * density(spread) * step(0.5, spread) * (1.0 - in_front(there.a, widest)) * saturate(spread - length(vec2f(off)) + 1.0);
      }
    }
    if (back.a > 0.0) { back = vec4f(back.rgb / back.a, 1.0); } else { front = vec4f(own.rgb, 1.0) * own_front + front * (1.0 - own_front); }
  }
  return Layers(back, front);
}

fn first_way(ring: i32, rings: i32, radius: f32) -> vec2f {
  let half_turn = 3.1415927 / f32(ring * 8);
  return vec2f(cos(half_turn), sin(half_turn)) * radius * f32(ring) / f32(rings);
}

fn next_way(way: vec2f, n: i32) -> vec2f {
  let turn = 6.2831853 / f32(n);
  let by = vec2f(cos(turn), sin(turn));
  return vec2f(way.x * by.x - way.y * by.y, way.x * by.y + way.y * by.x);
}
""");

    private static readonly ShaderSource MedianShader = Shader("median", """
@group(0) @binding(1) var back_layer: texture_2d<f32>;
@group(0) @binding(2) var front_layer: texture_2d<f32>;
""" + LayersWgsl + """
fn median(v_in: array<vec4f, 9>) -> vec4f {
  var v = v_in;
  var t: vec4f;
""" + Sorting([(1, 2), (4, 5), (7, 8), (0, 1), (3, 4), (6, 7), (1, 2), (4, 5), (7, 8), (0, 3), (5, 8), (4, 7), (3, 6), (1, 4), (2, 5), (4, 7), (4, 2), (6, 4), (4, 2)]) + """
  return v[4];
}

@fragment fn fs(in: Fullscreen) -> Layers {
  let last = vec2i(textureDimensions(back_layer)) - 1;
  let px = vec2i(in.position.xy);
  var back: array<vec4f, 9>;
  var front: array<vec4f, 9>;
  for (var i = 0; i < 9; i += 1) {
    let at = clamp(px + vec2i(i % 3, i / 3) - 1, vec2i(0), last);
    back[i] = textureLoad(back_layer, at, 0);
    front[i] = textureLoad(front_layer, at, 0);
  }
  return Layers(median(back), median(front));
}
""");

    private static readonly ShaderSource ApplyShader = Shader("apply", """
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var back_layer: texture_2d<f32>;
@group(0) @binding(3) var front_layer: texture_2d<f32>;
@group(0) @binding(4) var lin_sampler: sampler;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let at = in.position.xy * 0.5 / vec2f(textureDimensions(back_layer));
  let back = textureSampleLevel(back_layer, lin_sampler, at, 0.0);
  let front = textureSampleLevel(front_layer, lin_sampler, at, 0.0);
  let c = confusion(textureLoad(scene_depth, vec2i(in.position.xy), 0));
  let behind = select(0.0, smoothstep(0.5, 1.0, abs(c)), back.a > 0.0) * (1.0 - front.a);
  return vec4f(back.rgb / max(back.a, 1e-4) * behind + front.rgb, behind + front.a);
}
""");

    private static ShaderSource Shader(string name, string code) => ShaderSource.RawShader(
        $"{FeatureId}.{name}",
        LensWgsl + code.Replace("TILE", TileSize.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) + FullscreenPass.VertexShader);

    private static string Sorting((int Low, int High)[] pairs) =>
        string.Concat(pairs.Select(static p => $"  t = min(v[{p.Low}], v[{p.High}]); v[{p.High}] = max(v[{p.Low}], v[{p.High}]); v[{p.Low}] = t;\n"));

    public static IViewFeature Create(GpuSession session, IFrameInputs frame, Func<string, ViewMode> modeOf) =>
        new DelegateViewFeature(
            FeatureId,
            after:
            [
                "icicle.opaque", "icicle.visResolve", "icicle.outline", "icicle.visOutline", "icicle.sky", "icicle.motion_vectors",
                "icicle.transparent", "icicle.visTransparent", "icicle.particles.render",
            ],
            before: ["icicle.upscale", "icicle.tonemap"],
            setup: (graph, context) =>
            {
                var view = CameraView.FromContext(context);
                if (context.Options.TryGetValue("postProcess", out var pp) && pp is false) return;
                if (frame.PostProcess is not { DofEnabled: true, DofBlurScale: > 0f } post || view.IsOrthographic) return;
                if (modeOf(view.Id) is not (ViewMode.Lit or ViewMode.LitWireframe)) return;
                if (graph.TryPublished<GraphTexture>(PublishedResources.SceneColor) is not { } color ||
                    graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth) is not { } depth) return;

                var (width, height) = OpaqueGeometry.OpaqueGeometry.ViewSizeOf(view);
                var (halfWidth, halfHeight) = ((width + 1u) / 2u, (height + 1u) / 2u);

                var focalLength = FilmHeight / 2f * MathF.Abs(view.Projection[5]);
                // No lens focuses nearer than at twice its focal length; there it stops blurring more.
                var atInfinity = post.DofBlurScale * focalLength * focalLength /
                    (2f * post.DofAperture * MathF.Max(post.DofFocusDistance - focalLength, focalLength)) / FilmHeight * height / 2f;
                // The radius is atInfinity * (1 - focus / distance), and 1 / distance = (depth + p10) / p14.
                var perDepth = -atInfinity * post.DofFocusDistance / view.Projection[14];
                var most = MostOfHeight * height / 2f;
                var uniforms = graph.UploadBuffer<float>(
                    "icicle.dof.lens", [atInfinity + perDepth * view.Projection[10], perDepth, most, MathF.Ceiling(most / TileSize)]);

                GraphTexture Target(string name, uint divide = 1u, GpuTextureFormat format = GpuTextureFormat.Rgba16Float) =>
                    graph.CreateTexture($"icicle.dof.{name}", new GraphTextureDescriptor
                    {
                        Format = format,
                        Size = [(halfWidth + divide - 1u) / divide, (halfHeight + divide - 1u) / divide],
                    });
                void Pass(string name, ShaderSource shader, GraphTexture[] targets, PassBinding[] bindings, bool lens = false, GpuTextureFormat format = GpuTextureFormat.Rgba16Float, GpuBlendState? blend = null) =>
                    FullscreenPass.Add(graph, session, new FullscreenPassSpec
                    {
                        Name = $"dof_{name}",
                        Key = $"{FeatureId}.{name}",
                        Shader = () => shader,
                        Fragment = new FragmentStageState
                        {
                            EntryPoint = "fs",
                            Targets = [.. targets.Select(_ => new GpuColorTargetState { Format = format, Blend = blend })],
                        },
                        Color = targets,
                        Bindings = new Dictionary<uint, PassBinding>(
                            bindings.Select(static (binding, i) => KeyValuePair.Create((uint)i + 1u, binding))
                                .Concat(lens ? [KeyValuePair.Create<uint, PassBinding>(0u, GraphAccess.Read(uniforms, GraphBufferUsage.Uniform))] : [])),
                    });
                static PassBinding Sampled(GraphTexture texture) => GraphAccess.Read(texture, GraphTextureUsage.Sampled);

                var linear = PassBinding.Of(CompositeFeature.LinearSampler(session));

                var halved = Target("halved");
                Pass("halve", HalveShader, [halved], [Sampled(color), Sampled(depth)], lens: true);
                var (tiles, reach) = (Target("tiles", TileSize, GpuTextureFormat.R16Float), Target("reach", TileSize, GpuTextureFormat.R16Float));
                Pass("tiles", TilesShader, [tiles], [Sampled(halved)], format: GpuTextureFormat.R16Float);
                Pass("reach", ReachShader, [reach], [Sampled(tiles)], lens: true, format: GpuTextureFormat.R16Float);
                GraphTexture[] filled = [Target("filledBack"), Target("filledFront")], gathered = [Target("back"), Target("front")], smooth = [Target("smoothBack"), Target("smoothFront")];
                Pass("fill", FillShader, filled, [Sampled(halved), Sampled(reach)]);
                Pass("gather", GatherShader, gathered, [Sampled(filled[0]), Sampled(filled[1]), Sampled(reach), linear]);
                Pass("median", MedianShader, smooth, [Sampled(gathered[0]), Sampled(gathered[1])]);
                Pass(
                    "apply", ApplyShader, [color], [Sampled(depth), Sampled(smooth[0]), Sampled(smooth[1]), linear], lens: true,
                    blend: new GpuBlendState
                    {
                        Color = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha),
                        Alpha = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.Zero, GpuBlendFactor.One),
                    });
            });
}
