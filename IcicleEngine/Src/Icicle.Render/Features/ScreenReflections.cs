using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Features;

/// <summary>
/// <c>icicle.ssr</c>: opaque surfaces reflect what the picture shows. Follows one mirrored ray per pixel through the depth buffer,
/// blurs what the rays found by roughness and by how far away it is, and puts it in place of the light the surface took from
/// probes and sky (<see cref="PublishedResources.SceneSurface"/>). Where a ray finds nothing that light stays.
/// Adds no pass when it is off.
/// </summary>
public static class ScreenReflections
{
    public const string FeatureId = "icicle.ssr";

    /// <summary>Each level is half as sharp as the one before.</summary>
    private const uint BlurLevels = 7;

    private const string CommonWgsl = """
struct Reflections {
  projection: mat4x4f,
  inv_projection: mat4x4f,
  view_from_world: mat4x4f,
  intensity: f32,
  max_roughness: f32,
  thickness: f32,
  // Pixels a meter spans at a distance of one meter, or everywhere where rays are parallel.
  pixels_per_meter: f32,
  parallel: u32,
}

struct Surface {
  normal: vec3f,
  weight: vec3f,
  roughness: f32,
  reflected: vec3f,
}

fn view_position(uv: vec2f, depth: f32) -> vec3f {
  let p = frame.inv_projection * vec4f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0);
  return p.xyz / p.w;
}

// Undoes `icicle::gi::packed_surface`.
fn unpack_surface(packed: vec4u) -> Surface {
  let e = unpack2x16snorm(packed.x);
  var n = vec3f(e, 1.0 - abs(e.x) - abs(e.y));
  if (n.z < 0.0) { n = vec3f((1.0 - abs(n.yx)) * select(vec2f(-1.0), vec2f(1.0), n.xy >= vec2f(0.0)), n.z); }
  let weight = unpack4x8unorm(packed.y);
  let bits = vec3u(packed.z, packed.z >> 9u, packed.z >> 18u) & vec3u(511u);
  return Surface(normalize(n), weight.rgb, weight.a, vec3f(bits) * exp2(f32(packed.z >> 27u) - 24.0));
}

fn strength(s: Surface) -> f32 {
  if (all(s.weight == vec3f(0.0))) { return 0.0; }
  return frame.intensity * (1.0 - smoothstep(0.75 * frame.max_roughness, frame.max_roughness, s.roughness));
}
""";

    private static readonly ShaderSource TraceShader = ShaderSource.RawShader(
        $"{FeatureId}.trace",
        """
@group(0) @binding(0) var<uniform> frame: Reflections;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var scene_normal: texture_2d<f32>;
@group(0) @binding(3) var scene_surface: texture_2d<u32>;
@group(0) @binding(4) var scene_color: texture_2d<f32>;
@group(0) @binding(5) var found: texture_storage_2d<rgba16float, write>;
@group(0) @binding(6) var reach: texture_storage_2d<rgba16float, write>;

const most_steps = 64.0;
const refinements = 6u;

""" + CommonWgsl + """

fn project(p: vec3f) -> vec3f {
  let clip = frame.projection * vec4f(p, 1.0);
  return clip.xyz / clip.w;
}

fn pixel_of(ndc: vec2f, size: vec2f) -> vec2i {
  return clamp(vec2i((ndc * vec2f(0.5, -0.5) + 0.5) * size), vec2i(0), vec2i(size) - 1);
}

// How far in front of the eye a depth lies.
fn distance_of(depth: f32) -> f32 {
  return -view_position(vec2f(0.5), depth).z;
}

struct Hit {
  ndc: vec3f,
  strength: f32,
}

fn trace(start: vec3f, dir: vec3f, size: vec2f) -> Hit {
  // Positions on the screen and depths are both linear along the projected ray, so it is followed there.
  var reach_of_ray = 1e4;
  if (dir.z > 0.0) {
    let near = distance_of(1.0);
    reach_of_ray = min(reach_of_ray, 0.98 * max(-near - start.z, 0.0) / dir.z);
  }
  let begin = project(start);
  let along = project(start + dir * reach_of_ray) - begin;
  var end = 1.0;
  let to_border = (select(vec2f(-1.0), vec2f(1.0), along.xy > vec2f(0.0)) - begin.xy) / along.xy;
  if (abs(along.x) > 1e-7) { end = min(end, to_border.x); }
  if (abs(along.y) > 1e-7) { end = min(end, to_border.y); }
  if (along.z < 0.0) { end = min(end, -begin.z / along.z); }
  let pixels = length(along.xy * end * 0.5 * size);
  if (pixels < 1.0) { return Hit(vec3f(0.0), 0.0); }

  // Short steps near the surface, where contacts are seen, and longer ones far off.
  let steps = clamp(ceil(pixels), 1.0, most_steps);
  var before = 0.0;
  for (var i = 1.0; i <= steps; i += 1.0) {
    var t = end * pow(i / steps, 1.5);
    let at = begin + along * t;
    let shown = textureLoad(scene_depth, pixel_of(at.xy, size), 0);
    // Behind what is shown here, and it went through it, unless it was well behind it all the way.
    if (shown > at.z && min(distance_of(at.z), distance_of((begin + along * before).z)) <= distance_of(shown) + frame.thickness) {
      var front = before;
      for (var k = 0u; k < refinements; k += 1u) {
        let middle = 0.5 * (front + t);
        let m = begin + along * middle;
        if (textureLoad(scene_depth, pixel_of(m.xy, size), 0) > m.z) { t = middle; } else { front = middle; }
      }
      let hit = begin + along * t;
      let px = pixel_of(hit.xy, size);
      let gap = distance_of(hit.z) - distance_of(textureLoad(scene_depth, px, 0));
      // It goes on where it slipped past an edge, and where it leaves the surface: that is the one it started from, or a back.
      if (gap <= frame.thickness && dot(textureLoad(scene_normal, px, 0).xyz, dir) < 0.0) {
        let border = smoothstep(vec2f(0.0), vec2f(0.15), 1.0 - abs(hit.xy));
        return Hit(hit, border.x * border.y);
      }
      t = end * pow(i / steps, 1.5);
    }
    before = t;
  }
  return Hit(vec3f(0.0), 0.0);
}

@compute @workgroup_size(8, 8) fn cs(@builtin(global_invocation_id) id: vec3u) {
  let dims = textureDimensions(scene_depth);
  if (any(id.xy >= dims)) { return; }
  let size = vec2f(dims);
  let depth = textureLoad(scene_depth, id.xy, 0);
  let s = unpack_surface(textureLoad(scene_surface, id.xy, 0));
  var color = vec4f(0.0);
  var meters = 0.0;
  if (depth > 0.0 && strength(s) > 0.0) {
    let p = view_position((vec2f(id.xy) + 0.5) / size, depth);
    let n = normalize((frame.view_from_world * vec4f(s.normal, 0.0)).xyz);
    let dir = reflect(select(normalize(p), vec3f(0.0, 0.0, -1.0), frame.parallel != 0u), n);
    let start = p + textureLoad(scene_normal, id.xy, 0).xyz * (0.002 * -p.z + 0.002);
    let hit = trace(start, dir, size);
    if (hit.strength > 0.0) {
      let light = min(max(textureLoad(scene_color, pixel_of(hit.ndc.xy, size), 0).rgb, vec3f(0.0)), vec3f(64.0));
      color = vec4f(light, 1.0) * hit.strength;
      meters = min(distance(p, view_position(hit.ndc.xy * vec2f(0.5, -0.5) + 0.5, hit.ndc.z)), 1e4) * hit.strength;
    }
  }
  textureStore(found, id.xy, color);
  textureStore(reach, id.xy, vec4f(meters, 0.0, 0.0, 0.0));
}
""");

    private static readonly ShaderSource BlurShader = ShaderSource.RawShader(
        $"{FeatureId}.blur",
        """
@group(0) @binding(0) var sharper: texture_2d<f32>;
@group(0) @binding(1) var smooth_sampler: sampler;
@group(0) @binding(2) var blurred: texture_storage_2d<rgba16float, write>;
@group(0) @binding(3) var sharper_reach: texture_2d<f32>;
@group(0) @binding(4) var blurred_reach: texture_storage_2d<rgba16float, write>;

@compute @workgroup_size(8, 8) fn cs(@builtin(global_invocation_id) id: vec3u) {
  let size = textureDimensions(blurred);
  if (any(id.xy >= size)) { return; }
  let uv = (vec2f(id.xy) + 0.5) / vec2f(size);
  let t = 1.0 / vec2f(textureDimensions(sharper));
  var sum = vec4f(0.0);
  var meters = 0.0;
  for (var y = -1.0; y <= 1.0; y += 2.0) {
    for (var x = -1.0; x <= 1.0; x += 2.0) {
      let at = uv + vec2f(x, y) * t;
      sum += textureSampleLevel(sharper, smooth_sampler, at, 0.0);
      meters += textureSampleLevel(sharper_reach, smooth_sampler, at, 0.0).r;
    }
  }
  textureStore(blurred, id.xy, sum * 0.25);
  textureStore(blurred_reach, id.xy, vec4f(meters * 0.25, 0.0, 0.0, 0.0));
}
""");

    private static readonly ShaderSource ApplyShader = ShaderSource.RawShader(
        $"{FeatureId}.apply",
        """
@group(0) @binding(0) var<uniform> frame: Reflections;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var scene_surface: texture_2d<u32>;
@group(0) @binding(3) var found: texture_2d<f32>;
@group(0) @binding(4) var reach: texture_2d<f32>;
@group(0) @binding(5) var smooth_sampler: sampler;

""" + CommonWgsl + """

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let px = vec2i(in.position.xy);
  let s = unpack_surface(textureLoad(scene_surface, px, 0));
  let strength = strength(s);
  if (strength <= 0.0) { discard; }

  // The rays of a rough surface spread like a cone. How far away what they meet is, the widest cone tells.
  let away = select(-view_position(in.uv, textureLoad(scene_depth, px, 0)).z, 1.0, frame.parallel != 0u);
  let spread = s.roughness * s.roughness * frame.pixels_per_meter;
  let widest = spread / away;
  var level = 0.0;
  if (widest > 1.0 || frame.parallel != 0u) {
    let around = log2(max(widest, 1.0)) + 1.0;
    let hits = textureSampleLevel(found, smooth_sampler, in.uv, around).a;
    if (hits <= 0.0) { discard; }
    let meters = textureSampleLevel(reach, smooth_sampler, in.uv, around).r / hits;
    level = log2(max(select(widest * away * meters / (away + meters), spread * meters, frame.parallel != 0u), 1.0));
  }
  let seen = textureSampleLevel(found, smooth_sampler, in.uv, level) * strength;
  if (seen.a <= 0.0) { discard; }
  return vec4f(s.weight * seen.rgb - s.reflected * seen.a, 0.0);
}
""" + FullscreenPass.VertexShader);

    private static readonly SharedKey<IGpuSampler> SamplerKey = new(static session => session.Device.CreateSampler(new GpuSamplerDescriptor
    {
        Label = "icicle.ssr.smooth",
        MagFilter = GpuFilterMode.Linear,
        MinFilter = GpuFilterMode.Linear,
        MipmapFilter = GpuFilterMode.Linear,
        AddressModeU = GpuAddressMode.ClampToEdge,
        AddressModeV = GpuAddressMode.ClampToEdge,
    }));

    /// <summary>Whether a View shows screen-space reflections, for which its opaque pass records the surfaces it shades.</summary>
    public static bool IsOn(CameraView view, PostProcessSettings? post, ViewMode mode) =>
        post is { SsrEnabled: true, SsrIntensity: > 0f, SsrMaxRoughness: > 0f } &&
        mode is ViewMode.Lit or ViewMode.LitWireframe &&
        view.Path.Features.Contains(FeatureId);

    private static CachedPipeline<IGpuComputePipeline> Compute(GpuSession session, string name, ShaderSource shader) =>
        session.Pipelines.Compute(name, new ComputePipelineRequest(
            () => shader,
            new ComputePipelineState { Label = name, Compute = new ComputeStageState { EntryPoint = "cs" } }));

    public static IViewFeature Create(GpuSession session, IFrameInputs frame) =>
        new DelegateViewFeature(
            FeatureId,
            after: ["icicle.opaque", "icicle.visResolve"],
            before: ["icicle.wireframe", "icicle.outline", "icicle.visOutline", "icicle.ssao", "icicle.volumetricFog", "icicle.sky", "icicle.upscale", "icicle.tonemap"],
            setup: (graph, context) =>
            {
                if (graph.TryPublished<GraphTexture>(PublishedResources.SceneSurface) is not { } surface || frame.PostProcess is not { } post) return;
                var color = graph.Published<GraphTexture>(PublishedResources.SceneColor);
                var depth = graph.Published<GraphTexture>(PublishedResources.SceneDepth);
                var normal = graph.Published<GraphTexture>(PublishedResources.SceneNormal);
                var view = CameraView.FromContext(context);
                var (width, height) = OpaqueGeometry.OpaqueGeometry.ViewSizeOf(view);

                var projection = view.JitteredProjection ?? view.Projection;
                Span<float> data = stackalloc float[56];
                data.Clear();
                projection.CopyTo(data);
                ViewMath.Invert(projection).CopyTo(data[16..]);
                ViewMath.Invert(ViewMath.FromAffine(view.Transform)).CopyTo(data[32..]);
                data[48] = post.SsrIntensity;
                data[49] = post.SsrMaxRoughness;
                data[50] = post.SsrThickness;
                data[51] = MathF.Abs(projection[5]) * 0.5f * height;
                data[52] = BitConverter.UInt32BitsToSingle(view.IsOrthographic ? 1u : 0u);
                var uniforms = graph.UploadBuffer<float>("icicle.ssr.frame", data);

                var levels = Math.Min(BlurLevels, (uint)System.Numerics.BitOperations.Log2(Math.Max(width, height)) + 1u);
                var found = graph.CreateTexture("icicle.ssr.found", new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.Rgba16Float,
                    Size = [width, height],
                    MipLevelCount = levels,
                });
                // Meters to what was found, in the same levels: a pixel's share of them over its share of hits is how far away its hits are.
                var reach = graph.CreateTexture("icicle.ssr.reach", new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.Rgba16Float,
                    Size = [width, height],
                    MipLevelCount = levels,
                });
                var smooth = session.Shared(SamplerKey);
                var trace = Compute(session, "icicle.ssr.trace", TraceShader);
                var blur = Compute(session, "icicle.ssr.blur", BlurShader);
                static GpuTextureViewDescriptor Level(uint level) => new() { BaseMipLevel = level, MipLevelCount = 1 };

                graph.ComputePass(
                    "ssr_trace",
                    new PassDeclaration
                    {
                        Reads =
                        [
                            GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                            GraphAccess.Read(depth, GraphTextureUsage.Sampled),
                            GraphAccess.Read(normal, GraphTextureUsage.Sampled),
                            GraphAccess.Read(surface, GraphTextureUsage.Sampled),
                            GraphAccess.Read(color, GraphTextureUsage.Sampled),
                        ],
                        Writes = [GraphAccess.Write(found, GraphTextureUsage.Storage), GraphAccess.Write(reach, GraphTextureUsage.Storage)],
                    },
                    (pass, r) =>
                    {
                        if (trace.Pipeline is not { } tracing || blur.Pipeline is not { } blurring) return;
                        var target = r.Texture(found);
                        var distances = r.Texture(reach);
                        pass.SetPipeline(tracing);
                        pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                        {
                            Label = "icicle.ssr.trace",
                            Layout = tracing.GetBindGroupLayout(0),
                            Entries =
                            [
                                GpuBindGroupEntry.FromBuffer(0, r.Buffer(uniforms)),
                                GpuBindGroupEntry.FromTextureView(1, r.Texture(depth).CreateView()),
                                GpuBindGroupEntry.FromTextureView(2, r.Texture(normal).CreateView()),
                                GpuBindGroupEntry.FromTextureView(3, r.Texture(surface).CreateView()),
                                GpuBindGroupEntry.FromTextureView(4, r.Texture(color).CreateView()),
                                GpuBindGroupEntry.FromTextureView(5, r.TrackTransient(target.CreateView(Level(0)))),
                                GpuBindGroupEntry.FromTextureView(6, r.TrackTransient(distances.CreateView(Level(0)))),
                            ],
                        })));
                        pass.DispatchWorkgroups((width + 7u) / 8u, (height + 7u) / 8u);

                        pass.SetPipeline(blurring);
                        for (var level = 1u; level < levels; level++)
                        {
                            pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                            {
                                Label = "icicle.ssr.blur",
                                Layout = blurring.GetBindGroupLayout(0),
                                Entries =
                                [
                                    GpuBindGroupEntry.FromTextureView(0, r.TrackTransient(target.CreateView(Level(level - 1u)))),
                                    GpuBindGroupEntry.FromSampler(1, smooth),
                                    GpuBindGroupEntry.FromTextureView(2, r.TrackTransient(target.CreateView(Level(level)))),
                                    GpuBindGroupEntry.FromTextureView(3, r.TrackTransient(distances.CreateView(Level(level - 1u)))),
                                    GpuBindGroupEntry.FromTextureView(4, r.TrackTransient(distances.CreateView(Level(level)))),
                                ],
                            })));
                            pass.DispatchWorkgroups((Math.Max(1u, width >> (int)level) + 7u) / 8u, (Math.Max(1u, height >> (int)level) + 7u) / 8u);
                        }
                    });

                FullscreenPass.Add(graph, session, new FullscreenPassSpec
                {
                    Name = "ssr_apply",
                    Key = "icicle.ssr.apply",
                    Shader = static () => ApplyShader,
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets =
                        [
                            new GpuColorTargetState
                            {
                                Format = GpuTextureFormat.Rgba16Float,
                                Blend = new GpuBlendState
                                {
                                    Color = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.One),
                                    Alpha = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.Zero, GpuBlendFactor.One),
                                },
                            },
                        ],
                    },
                    Color = [color],
                    Bindings = new Dictionary<uint, PassBinding>
                    {
                        [0] = GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(depth, GraphTextureUsage.Sampled),
                        [2] = GraphAccess.Read(surface, GraphTextureUsage.Sampled),
                        [3] = GraphAccess.Read(found, GraphTextureUsage.Sampled),
                        [4] = GraphAccess.Read(reach, GraphTextureUsage.Sampled),
                        [5] = PassBinding.Of(smooth),
                    },
                });
            });
}
