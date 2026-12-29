using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Features;

/// <summary>
/// <c>icicle.motionBlur</c>: what moves on the screen blurs over the way it makes while the shutter is open, half of it before and
/// half after where it is now. Something fast spreads over what is behind it, and nothing gives light to what stands still before it.
/// The shutter is open for a time and not for a part of the frame, so the blur does not depend on the frame rate.
/// Shortcut: what has no motion vectors (particles, glass) moves with the surface behind it, until such things are drawn in layers.
/// </summary>
public static class MotionBlur
{
    public const string FeatureId = "icicle.motionBlur";

    /// <summary>The longest blur to each side of a point, as a part of the height of the View. One tile is as large.</summary>
    private const uint TilesPerHeight = 32;

    private const string CommonWgsl = """
struct Shutter {
  // From motion vectors to half of the way while the shutter is open, in rendered pixels.
  scale: f32,
  most: f32,
  tile: u32,
  is_flat: u32,
  distance_from_depth: vec2f,
}
@group(0) @binding(0) var<uniform> shutter: Shutter;

fn half_way(motion: vec2f) -> vec2f {
  let way = motion * shutter.scale;
  return way * min(1.0, shutter.most / max(length(way), 1e-4));
}

""";

    private static readonly ShaderSource TilesShader = Shader("tiles", """
@group(0) @binding(1) var motion: texture_2d<f32>;

/** The longest way in each tile. */
@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let size = textureDimensions(motion);
  let first = vec2u(in.position.xy) * shutter.tile;
  let end = min(first + shutter.tile, size);
  var longest = vec2f(0.0);
  for (var y = first.y; y < end.y; y += 1u) {
    for (var x = first.x; x < end.x; x += 1u) {
      let way = textureLoad(motion, vec2u(x, y), 0).xy;
      if (dot(way, way) > dot(longest, longest)) { longest = way; }
    }
  }
  return vec4f(half_way(longest), 0.0, 0.0);
}
""");

    private static readonly ShaderSource AroundShader = ShaderSource.RawShader($"{FeatureId}.around", """
@group(0) @binding(1) var tiles: texture_2d<f32>;

/** The longest way in each tile and those next to it, from where something can come into it. */
@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let last = vec2i(textureDimensions(tiles)) - 1;
  var longest = vec2f(0.0);
  for (var i = 0; i < 9; i += 1) {
    let way = textureLoad(tiles, clamp(vec2i(in.position.xy) + vec2i(i % 3, i / 3) - 1, vec2i(0), last), 0).xy;
    if (dot(way, way) > dot(longest, longest)) { longest = way; }
  }
  return vec4f(longest, 0.0, 0.0);
}
""" + FullscreenPass.VertexShader);

    private static readonly ShaderSource BlurShader = Shader("blur", """
@group(0) @binding(1) var scene_color: texture_2d<f32>;
@group(0) @binding(2) var motion: texture_2d<f32>;
@group(0) @binding(3) var scene_depth: texture_depth_2d;
@group(0) @binding(4) var around: texture_2d<f32>;
@group(0) @binding(5) var lin_sampler: sampler;

fn distance_at(px: vec2i) -> f32 {
  let depth = textureLoad(scene_depth, px, 0);
  let k = shutter.distance_from_depth;
  if (shutter.is_flat != 0u) { return k.x + k.y * depth; }
  return min(k.x / max(depth + k.y, 1e-9), 1e6);
}

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let own = textureLoad(scene_color, vec2i(in.position.xy), 0);
  let rendered = vec2f(textureDimensions(motion));
  let last = vec2i(rendered) - 1;
  let at = in.uv * rendered;
  let px = vec2i(at);
  let way = textureLoad(around, px / i32(shutter.tile), 0).xy;
  let reach = length(way);
  if (reach < 0.5) { return own; }

  let along = way / reach;
  let own_distance = distance_at(px);
  let own_way = abs(dot(half_way(textureLoad(motion, px, 0).xy), along));
  let n = i32(clamp(ceil(reach * 0.5), 1.0, 12.0));
  let gap = reach / f32(n);
  // Neighbors look at other places in the gaps, always the same ones.
  let shift = (f32(px.x & 1) * 0.5 - 0.25) * (f32(px.y & 1) * 2.0 - 1.0);
  var sum = vec4f(0.0);
  var weights = 0.0;
  for (var i = -n; i < n; i += 1) {
    let off = (f32(i) + 0.5 + shift) * gap;
    let there = at + along * off;
    let there_px = clamp(vec2i(there), vec2i(0), last);
    let there_way = abs(dot(half_way(textureLoad(motion, there_px, 0).xy), along));
    // Whether it is behind this pixel, which then has to be on the move to show it, or before it, and comes here itself.
    let behind = saturate(0.5 + 10.0 * (distance_at(there_px) - own_distance) / own_distance);
    let away = max(abs(off) - gap, 0.0);
    let weight = behind * saturate((own_way - away) / gap) + (1.0 - behind) * saturate((there_way - away) / gap);
    sum += textureSampleLevel(scene_color, lin_sampler, there / rendered, 0.0) * weight;
    weights += weight;
  }
  return mix(own, sum / max(weights, 1e-4), weights / f32(2 * n));
}
""");

    private static ShaderSource Shader(string name, string code) =>
        ShaderSource.RawShader($"{FeatureId}.{name}", CommonWgsl + code + FullscreenPass.VertexShader);

    /// <summary>Whether a View blurs what moves, for which it needs motion vectors.</summary>
    public static bool IsOn(CameraView view, IFrameInputs? frame, IReadOnlyDictionary<string, object?> options, ViewMode mode) =>
        frame is { PostProcess: { MotionBlurEnabled: true, MotionBlurShutter: > 0f }, DeltaTime: > 0f } &&
        !(options.TryGetValue("postProcess", out var pp) && pp is false) &&
        mode is ViewMode.Lit or ViewMode.LitWireframe &&
        view.Path.Features.Contains(FeatureId);

    public static IViewFeature Create(GpuSession session, IFrameInputs frame, Func<string, ViewMode> modeOf) =>
        new DelegateViewFeature(
            FeatureId,
            after: ["icicle.upscale"],
            before: ["icicle.tonemap"],
            publishes: [PublishedResources.MotionBlurredColor],
            setup: (graph, context) =>
            {
                var view = CameraView.FromContext(context);
                if (!IsOn(view, frame, context.Options, modeOf(view.Id))) return;
                if (graph.TryPublished<GraphTexture>(PublishedResources.MotionVectors) is not { } motion ||
                    graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth) is not { } depth) return;
                var upscaled = graph.TryPublished<GraphTexture>(PublishedResources.UpscaledColor);
                var color = upscaled ?? graph.Published<GraphTexture>(PublishedResources.SceneColor);
                var rendered = OpaqueGeometry.OpaqueGeometry.ViewSizeOf(view);
                var shown = upscaled is null ? rendered : ((uint)view.Viewport.Width, (uint)view.Viewport.Height);

                var tile = (rendered.Height + TilesPerHeight - 1u) / TilesPerHeight;
                var (p10, p14) = (view.Projection[10], view.Projection[14]);
                PassBinding shutter = GraphAccess.Read(
                    graph.UploadBuffer<float>(
                        "icicle.motionBlur.shutter",
                        [
                            0.5f * frame.PostProcess!.MotionBlurShutter / frame.DeltaTime, tile,
                            BitConverter.UInt32BitsToSingle(tile), BitConverter.UInt32BitsToSingle(view.IsOrthographic ? 1u : 0u),
                            view.IsOrthographic ? p14 / p10 : p14, view.IsOrthographic ? -1f / p10 : p10, 0f, 0f,
                        ]),
                    GraphBufferUsage.Uniform);

                GraphTexture Target(string name, GpuTextureFormat format, uint width, uint height) =>
                    graph.CreateTexture(name, new GraphTextureDescriptor { Format = format, Size = [width, height] });
                void Pass(string name, ShaderSource shader, GraphTexture target, GpuTextureFormat format, params PassBinding[] bindings) =>
                    FullscreenPass.Add(graph, session, new FullscreenPassSpec
                    {
                        Name = $"motionBlur_{name}",
                        Key = $"{FeatureId}.{name}",
                        Shader = () => shader,
                        Fragment = new FragmentStageState { EntryPoint = "fs", Targets = [new GpuColorTargetState { Format = format }] },
                        Color = [target],
                        Bindings = bindings.Select(static (binding, i) => (binding, i)).ToDictionary(static x => (uint)x.i, static x => x.binding),
                    });
                static PassBinding Sampled(GraphTexture texture) => GraphAccess.Read(texture, GraphTextureUsage.Sampled);

                var (columns, rows) = ((rendered.Width + tile - 1u) / tile, (rendered.Height + tile - 1u) / tile);
                var tiles = Target("icicle.motionBlur.tiles", GpuTextureFormat.Rg16Float, columns, rows);
                Pass("tiles", TilesShader, tiles, GpuTextureFormat.Rg16Float, shutter, Sampled(motion));
                var around = Target("icicle.motionBlur.around", GpuTextureFormat.Rg16Float, columns, rows);
                Pass("around", AroundShader, around, GpuTextureFormat.Rg16Float, default, Sampled(tiles));
                var blurred = Target(PublishedResources.MotionBlurredColor, GpuTextureFormat.Rgba16Float, shown.Item1, shown.Item2);
                Pass(
                    "blur", BlurShader, blurred, GpuTextureFormat.Rgba16Float,
                    shutter, Sampled(color), Sampled(motion), Sampled(depth), Sampled(around), PassBinding.Of(CompositeFeature.LinearSampler(session)));
                graph.Publish(PublishedResources.MotionBlurredColor, blurred);
            });
}
