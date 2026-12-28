using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Features;

/// <summary>
/// <c>icicle.ssil</c>: opaque surfaces are lit by what the picture shows near them. Looks for horizons as ambient occlusion does,
/// at half the resolution: what raises the horizon fills an arc of it with its light, and the surface scatters that by its own
/// albedo (<see cref="PublishedResources.SceneSurface"/>). Adds no pass when it is off.
/// </summary>
public static class ScreenLight
{
    public const string FeatureId = "icicle.ssil";

    private const string CommonWgsl = """
struct Gathering {
  inv_projection: mat4x4f,
  radius: f32,
  intensity: f32,
  // Half-size pixels a meter spans at a distance of one meter, or everywhere where rays are parallel.
  pixels_per_meter: f32,
  parallel: u32,
}

// A half-size pixel stands for the picture's pixel at twice its position.
fn position(half_px: vec2i, away: f32, size: vec2u) -> vec3f {
  let uv = (vec2f(half_px * 2) + 0.5) / vec2f(size);
  let h = frame.inv_projection * vec4f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 1.0, 1.0);
  let near = h.xyz / h.w;
  return select(near * (away / -near.z), vec3f(near.xy, -away), frame.parallel != 0u);
}
""";

    // Normal and distance in one texture, and the light next to it: a far step costs one read, two where it finds something.
    private static readonly ShaderSource HalveShader = ShaderSource.RawShader(
        $"{FeatureId}.halve",
        """
@group(0) @binding(0) var<uniform> frame: Gathering;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var scene_normal: texture_2d<f32>;
@group(0) @binding(3) var scene_color: texture_2d<f32>;

""" + CommonWgsl + """

struct Halved {
  @location(0) surface: vec4f,
  @location(1) light: vec4f,
}

@fragment fn fs(in: Fullscreen) -> Halved {
  let last = vec2i(textureDimensions(scene_depth)) - 1;
  let px = min(vec2i(in.position.xy) * 2, last);
  let depth = textureLoad(scene_depth, px, 0);
  if (depth <= 0.0) { return Halved(vec4f(0.0), vec4f(0.0)); }
  let p = frame.inv_projection * vec4f(0.0, 0.0, depth, 1.0);
  var light = vec3f(0.0);
  for (var i = 0; i < 4; i += 1) {
    light += clamp(textureLoad(scene_color, min(px + vec2i(i & 1, i >> 1u), last), 0).rgb, vec3f(0.0), vec3f(64.0));
  }
  return Halved(vec4f(textureLoad(scene_normal, px, 0).xyz, -p.z / p.w), vec4f(light * 0.25, 0.0));
}
""" + FullscreenPass.VertexShader);

    private static readonly ShaderSource GatherShader = ShaderSource.RawShader(
        $"{FeatureId}.gather",
        """
@group(0) @binding(0) var<uniform> frame: Gathering;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var surfaces: texture_2d<f32>;
@group(0) @binding(3) var lights: texture_2d<f32>;
@group(0) @binding(4) var smooth_sampler: sampler;

const slices = 4u;
const steps = 8u;
const half_pi = 1.57079633;

""" + CommonWgsl + """

// How much of the light from every direction between the eye's and `h` falls on a surface tilted by `gamma`, within one slice.
fn arc(h: f32, gamma: f32, sin_gamma: f32, cos_gamma: f32) -> f32 {
  return 0.25 * (-cos(2.0 * h - gamma) + cos_gamma + 2.0 * h * sin_gamma);
}

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let size = textureDimensions(scene_depth);
  let dims = vec2i(textureDimensions(surfaces));
  let px = vec2i(in.position.xy);
  let here = textureLoad(surfaces, px, 0);
  if (here.w <= 0.0 || dot(here.xyz, here.xyz) < 1e-6) { return vec4f(0.0); }
  let n = normalize(here.xyz);
  let p = position(px, here.w, size);
  let v = select(normalize(-p), vec3f(0.0, 0.0, 1.0), frame.parallel != 0u);
  let origin = p + n * clamp(here.w * 0.003, 0.001, 0.015);
  let reach = min(frame.radius * select(frame.pixels_per_meter / here.w, frame.pixels_per_meter, frame.parallel != 0u), 128.0);
  if (reach < 1.0) { return vec4f(0.0); }

  // Any 8 by 8 pixels take 64 different directions and distances, evenly spread, and the smoothing takes their mean.
  let m = vec2u(px);
  let q = m.x ^ m.y;
  let turn = ((q & 1u) << 5u) | ((m.y & 1u) << 4u) | ((q & 2u) << 2u) | ((m.y & 2u) << 1u) | ((q & 4u) >> 1u) | ((m.y & 4u) >> 2u);
  let rotation = (f32(turn) + 0.5) / 64.0;
  let shift = fract(f32(turn) * 0.61803399 + 0.5);

  var light = vec3f(0.0);
  var all = 0.0;
  for (var d = 0u; d < slices; d += 1u) {
    let phi = (f32(d) + rotation) * (3.14159265 / f32(slices));
    let omega = vec2f(cos(phi), sin(phi));
    let plane = cross(vec3f(omega.x, -omega.y, 0.0), v);
    if (dot(plane, plane) < 1e-6) { continue; }
    let plane_n = normalize(plane);
    let in_plane = n - plane_n * dot(n, plane_n);
    let share = length(in_plane);
    if (share < 1e-4) { continue; }
    let cos_gamma = clamp(dot(in_plane / share, v), -1.0, 1.0);
    let gamma = select(-1.0, 1.0, dot(in_plane, cross(v, plane_n)) >= 0.0) * acos(cos_gamma);
    let sin_gamma = sin(gamma);
    all += share * (cos_gamma + gamma * sin_gamma);

    for (var side = -1.0; side <= 1.0; side += 2.0) {
      var highest = -1.0;
      var open = arc(gamma + side * half_pi, gamma, sin_gamma, cos_gamma);
      for (var s = 0u; s < steps; s += 1u) {
        let t = (f32(s) + 0.25 + 0.75 * shift) / f32(steps);
        let along = max(1.0, t * t * t * reach);
        let sp = px + vec2i(round(omega * along * side));
        if (any(sp < vec2i(0)) || any(sp >= dims)) { break; }
        let there = textureLoad(surfaces, sp, 0);
        if (there.w <= 0.0) { continue; }
        let to = position(sp, there.w, size) - origin;
        let far = length(to);
        let rise = dot(to, v) / max(far, 1e-4);
        if (rise <= highest) { continue; }
        // What rises above all before it fills the arc between them with its light, unless it shows its back.
        highest = rise;
        let left = arc(clamp(side * acos(clamp(rise, -1.0, 1.0)), gamma - half_pi, gamma + half_pi), gamma, sin_gamma, cos_gamma);
        if (far < frame.radius && dot(there.xyz, to) < 0.0) {
          // Far steps are far apart: a blurred picture keeps what is small and bright from showing up as single bright pixels.
          let color = textureSampleLevel(lights, smooth_sampler, (vec2f(sp) + 0.5) / vec2f(dims), log2(max(along / 4.0, 1.0))).rgb;
          light += share * max(open - left, 0.0) * (1.0 - smoothstep(0.5 * frame.radius, frame.radius, far)) * color;
        }
        open = left;
      }
    }
  }
  return vec4f(light / max(all, 1e-4), 0.0);
}
""" + FullscreenPass.VertexShader);

    // The mean over the 8 by 8 pixels of the pattern, among those of the same surface, one axis at a time.
    private static readonly ShaderSource SmoothShader = ShaderSource.RawShader(
        $"{FeatureId}.smooth",
        """
@group(0) @binding(0) var<uniform> frame: Gathering;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var surfaces: texture_2d<f32>;
@group(0) @binding(3) var noisy: texture_2d<f32>;

""" + CommonWgsl + SameSurfaceWgsl + """

fn smoothed(px: vec2i, axis: vec2i) -> vec4f {
  let size = textureDimensions(scene_depth);
  let dims = vec2i(textureDimensions(surfaces));
  let here = textureLoad(surfaces, px, 0);
  if (here.w <= 0.0) { return vec4f(0.0); }
  let p = position(px, here.w, size);
  var sum = vec4f(0.0);
  for (var i = -4; i <= 4; i += 1) {
    let sp = px + axis * i;
    if (any(sp < vec2i(0)) || any(sp >= dims)) { continue; }
    let w = select(1.0, 0.5, abs(i) == 4) * same_surface(p, here.xyz, sp, textureLoad(surfaces, sp, 0), size);
    sum += vec4f(textureLoad(noisy, sp, 0).rgb, 1.0) * w;
  }
  return vec4f(sum.rgb / max(sum.a, 1e-4), 0.0);
}

@fragment fn across(in: Fullscreen) -> @location(0) vec4f { return smoothed(vec2i(in.position.xy), vec2i(1, 0)); }
@fragment fn down(in: Fullscreen) -> @location(0) vec4f { return smoothed(vec2i(in.position.xy), vec2i(0, 1)); }
""" + FullscreenPass.VertexShader);

    private const string SameSurfaceWgsl = """

fn same_surface(p: vec3f, n: vec3f, there_px: vec2i, there: vec4f, size: vec2u) -> f32 {
  if (there.w <= 0.0) { return 0.0; }
  let off_plane = abs(dot(n, position(there_px, there.w, size) - p));
  return exp(-off_plane / max(0.01 * -p.z, 0.005)) * pow(saturate(dot(n, there.xyz)), 8.0);
}
""";

    private static readonly ShaderSource ApplyShader = ShaderSource.RawShader(
        $"{FeatureId}.apply",
        """
@group(0) @binding(0) var<uniform> frame: Gathering;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var scene_normal: texture_2d<f32>;
@group(0) @binding(3) var scene_surface: texture_2d<u32>;
@group(0) @binding(4) var surfaces: texture_2d<f32>;
@group(0) @binding(5) var light: texture_2d<f32>;

""" + CommonWgsl + SameSurfaceWgsl + """

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let px = vec2i(in.position.xy);
  let albedo = unpack4x8unorm(textureLoad(scene_surface, px, 0).w).rgb;
  let depth = textureLoad(scene_depth, px, 0);
  if (depth <= 0.0 || all(albedo == vec3f(0.0))) { discard; }

  let size = textureDimensions(scene_depth);
  let uv = (vec2f(px) + 0.5) / vec2f(size);
  let h = frame.inv_projection * vec4f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0);
  let p = h.xyz / h.w;
  let n = textureLoad(scene_normal, px, 0).xyz;
  let last = vec2i(textureDimensions(surfaces)) - 1;
  // The half-size pixels around this one are the same to it or one step to the right and down.
  var sum = vec4f(0.0);
  for (var i = 0; i < 4; i += 1) {
    let hp = min(px / 2 + (px & vec2i(1)) * vec2i(i & 1, i >> 1u), last);
    // A trace of weight for all: at an edge where none is of the same surface, their mean has to do.
    sum += vec4f(textureLoad(light, hp, 0).rgb, 1.0) * (same_surface(p, n, hp, textureLoad(surfaces, hp, 0), size) + 1e-4);
  }
  return vec4f(albedo * frame.intensity * sum.rgb / sum.a, 0.0);
}
""" + FullscreenPass.VertexShader);

    /// <summary>Whether a View shows screen-space indirect light, for which its opaque pass records the surfaces it shades.</summary>
    public static bool IsOn(CameraView view, PostProcessSettings? post, ViewMode mode) =>
        post is { SsilEnabled: true, SsilIntensity: > 0f } &&
        mode is ViewMode.Lit or ViewMode.LitWireframe &&
        view.Path.Features.Contains(FeatureId);

    public static IViewFeature Create(GpuSession session, IFrameInputs frame) =>
        new DelegateViewFeature(
            FeatureId,
            after: ["icicle.opaque", "icicle.visResolve", "icicle.ssr", "icicle.wireframe", "icicle.outline", "icicle.visOutline", "icicle.ssao"],
            before: ["icicle.volumetricFog", "icicle.sky", "icicle.particles.render", "icicle.upscale", "icicle.tonemap"],
            setup: (graph, context) =>
            {
                var view = CameraView.FromContext(context);
                if (graph.TryPublished<GraphTexture>(PublishedResources.SceneSurface) is not { } surface || frame.PostProcess is not { } post) return;
                // Another effect may have asked for the surfaces. They are only there in the View Modes that show either.
                if (!IsOn(view, post, ViewMode.Lit)) return;
                var color = graph.Published<GraphTexture>(PublishedResources.SceneColor);
                var (width, height) = OpaqueGeometry.OpaqueGeometry.ViewSizeOf(view);
                var (halfWidth, halfHeight) = ((width + 1u) / 2u, (height + 1u) / 2u);

                var projection = view.JitteredProjection ?? view.Projection;
                Span<float> data = stackalloc float[20];
                ViewMath.Invert(projection).CopyTo(data);
                data[16] = post.SsilRadius;
                data[17] = post.SsilIntensity;
                data[18] = MathF.Abs(projection[5]) * 0.25f * height;
                data[19] = BitConverter.UInt32BitsToSingle(view.IsOrthographic ? 1u : 0u);
                PassBinding uniforms = GraphAccess.Read(graph.UploadBuffer<float>("icicle.ssil.frame", data), GraphBufferUsage.Uniform);
                PassBinding Sampled(GraphTexture texture) => GraphAccess.Read(texture, GraphTextureUsage.Sampled);
                var depth = Sampled(graph.Published<GraphTexture>(PublishedResources.SceneDepth));
                var normal = Sampled(graph.Published<GraphTexture>(PublishedResources.SceneNormal));

                GraphTexture Half(string name, uint levels = 1u) => graph.CreateTexture($"icicle.ssil.{name}", new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.Rgba16Float,
                    Size = [halfWidth, halfHeight],
                    MipLevelCount = levels,
                });
                void Pass(string name, ShaderSource shader, GraphTexture[] targets, string entry = "fs", GpuBlendState? blend = null, params PassBinding[] bindings) =>
                    FullscreenPass.Add(graph, session, new FullscreenPassSpec
                    {
                        Name = $"ssil_{name}",
                        Key = $"icicle.ssil.{name}",
                        Shader = () => shader,
                        Fragment = new FragmentStageState
                        {
                            EntryPoint = entry,
                            Targets = [.. targets.Select(_ => new GpuColorTargetState { Format = GpuTextureFormat.Rgba16Float, Blend = blend })],
                        },
                        Color = targets,
                        Bindings = bindings.Select((binding, i) => (binding, i)).ToDictionary(x => (uint)x.i, x => x.binding),
                    });

                var surfaces = Half("surfaces");
                var lights = Half("lights", BlurLevels.CountOf(halfWidth, halfHeight, 6u));
                Pass("halve", HalveShader, [surfaces, lights], bindings: [uniforms, depth, normal, Sampled(color)]);
                BlurLevels.Add(graph, session, "ssil_blur", lights);
                var (gathered, across, down) = (Half("gathered"), Half("across"), Half("down"));
                Pass("gather", GatherShader, [gathered], bindings: [uniforms, depth, Sampled(surfaces), Sampled(lights), PassBinding.Of(BlurLevels.Sampler(session))]);
                Pass("across", SmoothShader, [across], "across", bindings: [uniforms, depth, Sampled(surfaces), Sampled(gathered)]);
                Pass("down", SmoothShader, [down], "down", bindings: [uniforms, depth, Sampled(surfaces), Sampled(across)]);
                Pass(
                    "apply", ApplyShader, [color],
                    blend: new GpuBlendState
                    {
                        Color = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.One),
                        Alpha = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.Zero, GpuBlendFactor.One),
                    },
                    bindings: [uniforms, depth, normal, Sampled(surface), Sampled(surfaces), Sampled(down)]);
            });
}
