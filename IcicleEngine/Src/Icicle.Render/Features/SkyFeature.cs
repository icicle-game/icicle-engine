using System.Globalization;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Fog;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.Features;

/// <summary>
/// <c>icicle.sky</c>: pre-upscale HDR atmosphere pass at render resolution on <c>icicle.sceneColor</c> +
/// <c>icicle.sceneDepth</c>. Draws procedural/gradient/solid/HDRI sky onto background pixels (<c>depth == 0.0</c>)
/// and lays the fog over opaque geometry pixels (<c>depth &gt; 0.0</c>); height fog covers the background too.
/// Adds zero passes when neither is active.
/// </summary>
public static class SkyFeature
{
    public const string FeatureId = "icicle.sky";

    private static readonly string SkyCommonShaderBody = FogUniform.Wesl + string.Create(CultureInfo.InvariantCulture, $$"""
struct SkyUniforms {
  world_from_view: mat4x4f,
  inv_proj: mat4x4f,
  zenith_mode: vec4f,      // rgb = zenithColor, w = mode (0=procedural, 1=gradient, 2=solid, 3=hdri, 4=disabled)
  horizon_size: vec4f,     // rgb = horizonColor, w = sunDiscSize (radians)
  ground_intensity: vec4f, // rgb = groundColor, w = sunDiscIntensity
  sun_direction: vec4f,    // xyz = normalized
  sun_color: vec4f,
  sun_tint: vec4f,         // rgb = color of the disc and the halo, w = brightness of the halo
  cloud_color: vec4f,      // rgb = where the sun shines on them, w = cover
  cloud_shade: vec4f,      // rgb = where they are thick, w = how many there are to a slope of 1
  cloud_drift: vec4f,      // xy = how far they have moved, in clouds
  env: vec4f,              // x = bitcast<f32>(envHandle), y = envIntensity, z = envRotCos, w = envRotSin
  fog: Fog,
}

@group(0) @binding(0) var<uniform> sky: SkyUniforms;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var fog_volume: texture_2d_array<f32>;
@group(0) @binding(3) var fog_sampler: sampler;

fn sky_view_position(uv: vec2f, depth: f32) -> vec3f {
  let p = sky.inv_proj * vec4f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0);
  return p.xyz / p.w;
}

fn sky_ray_dir(uv: vec2f) -> vec3f {
  return normalize((sky.world_from_view * vec4f(sky_view_position(uv, 0.5) - sky_view_position(uv, 1.0), 0.0)).xyz);
}

fn sky_fog(uv: vec2f, depth: f32) -> vec4f {
  // What nothing covers is as far away as the fog goes, on the ray through the near plane.
  let seen = sky_view_position(uv, select(1.0, depth, depth > 0.0));
  var along = (sky.world_from_view * vec4f(seen, 0.0)).xyz;
  if (depth == 0.0) { along += sky_ray_dir(uv) * fog_sky_distance; }
  let ray = fog_ray(sky.fog, sky.world_from_view[3].y, along);
  let in_volume = fog_in_volume(sky.fog, fog_volume, fog_sampler, uv, ray.dist);
  // Linear and exp2 fog leave the background alone.
  if (depth == 0.0 && sky.fog.mode != fog_height) { return in_volume; }
  return fog_before(sky.fog, in_volume, ray, sky.sun_direction.xyz, sky.sun_color.rgb);
}

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let size = textureDimensions(scene_depth);
  let depth = textureLoad(scene_depth, min(vec2u(in.uv * vec2f(size)), size - vec2u(1u)), 0);
  if (depth > 0.0) {
    if (!has_fog(sky.fog)) { discard; }
    return sky_fog(in.uv, depth);
  }
  let background = sky_background(in.uv);
  if (sky.fog.mode != fog_height && sky.fog.volume_range == 0.0) { return background; }
  let fog = sky_fog(in.uv, depth);
  return fog + background * (1.0 - fog.a);
}

fn cloud_hash(at: vec2i) -> f32 {
  var h = u32(at.x) * 374761393u + u32(at.y) * 668265263u;
  h = (h ^ (h >> 13u)) * 1274126177u;
  return f32((h ^ (h >> 16u)) & 0xffffffu) / 16777215.0;
}

fn cloud_noise(p: vec2f) -> f32 {
  let cell = vec2i(floor(p));
  let f = fract(p);
  let u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
  return mix(
    mix(cloud_hash(cell), cloud_hash(cell + vec2i(1, 0)), u.x),
    mix(cloud_hash(cell + vec2i(0, 1)), cloud_hash(cell + vec2i(1, 1)), u.x), u.y);
}

// From 0 to 1 and 0.5 on average; each octave is turned, so that no grid shows.
fn cloud_density(at: vec2f, octaves: i32) -> f32 {
  var p = at;
  var sum = 0.0;
  var share = 0.516;
  for (var i = 0; i < octaves; i++) {
    sum += share * cloud_noise(p);
    p = vec2f(0.8 * p.x - 0.6 * p.y, 0.6 * p.x + 0.8 * p.y) * 2.03 + 17.3;
    share *= 0.5;
  }
  return sum;
}

// The color of the clouds in this direction, and in alpha how much of the sky they hide.
fn clouds(dir: vec3f) -> vec4f {
  let cover = sky.cloud_color.w;
  let fade = smoothstep({{SkyGradient.CloudsFrom}}, {{SkyGradient.CloudsTo}}, dir.y);
  if (cover <= 0.0 || fade == 0.0) { return vec4f(0.0); }
  // The layer bends down toward the horizon with the earth.
  let at = dir.xz / (dir.y + 0.12) * sky.cloud_shade.w - sky.cloud_drift.xy;
  let density = cloud_density(at, 5);
  let edge = mix(0.78, 0.18, cover);
  let thick = smoothstep(edge - 0.02, edge + 0.42, density);
  // The side toward the sun, where there is less cloud, is the bright one.
  let sunward = sky.sun_direction.xz / max(length(sky.sun_direction.xz), 1e-4);
  let rim = cloud_density(at, 3) - cloud_density(at + 0.22 * sunward, 3);
  let lit = saturate(0.95 - 0.95 * thick + 3.2 * rim);
  return vec4f(mix(sky.cloud_shade.rgb, sky.cloud_color.rgb, lit), smoothstep(edge - 0.06, edge + 0.14, density) * fade);
}

fn sky_eval_analytic(mode: u32, dir: vec3f) -> vec4f {
  if (mode == 2u) {
    return vec4f(sky.horizon_size.rgb, 1.0);
  }
  let up = dir.y;
  var col: vec3f;
  if (up >= 0.0) {
    let t = pow(saturate(up), 0.55);
    col = mix(sky.horizon_size.rgb, sky.zenith_mode.rgb, t);
  } else {
    let t = pow(saturate(-up), 0.45);
    col = mix(sky.horizon_size.rgb, sky.ground_intensity.rgb, t);
  }
  let cloud = clouds(dir);
  col = mix(col, cloud.rgb, cloud.a);
  if (mode == 0u) {
    let sun_dir = sky.sun_direction.xyz;
    let cos_angle = dot(dir, sun_dir);
    let angle = acos(clamp(cos_angle, -1.0, 1.0));
    let sun_radius = max(sky.horizon_size.w, 1e-4);
    let sun_intensity = sky.ground_intensity.w;
    let halo = (pow(saturate(cos_angle), 24.0) * 0.35 + pow(saturate(cos_angle), 256.0) * 0.8) * sky.sun_tint.w;
    let horizon_fade = smoothstep(-0.05, 0.05, dir.y);
    let disc = (1.0 - smoothstep(sun_radius * 0.85, sun_radius * 1.15, angle)) * sun_intensity;
    col += sky.sun_tint.rgb * (halo + disc * (1.0 - cloud.a)) * horizon_fade;
  }
  return vec4f(col, 1.0);
}
""");

    private static readonly ShaderSource StandaloneSkyShader = ShaderSource.RawShader(
        FeatureId,
        SkyCommonShaderBody + """

fn sky_background(uv: vec2f) -> vec4f {
  let mode = u32(sky.zenith_mode.w + 0.5);
  if (mode >= 4u) { return vec4f(0.0); }
  return sky_eval_analytic(select(mode, 0u, mode == 3u), sky_ray_dir(uv));
}
""" + FullscreenPass.VertexShader);

    private static readonly ShaderLibrary HdriSkyLibrary = new(
        "icicle_sky",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = "import icicle_texture::sample_level;\n" + DdgiBinding.OctEncodeWesl + "\n" + SkyCommonShaderBody + """

fn sky_background(uv: vec2f) -> vec4f {
  let mode = u32(sky.zenith_mode.w + 0.5);
  if (mode >= 4u) { return vec4f(0.0); }

  let dir = sky_ray_dir(uv);
  if (mode == 3u) {
    let handle = bitcast<u32>(sky.env.x);
    if (handle != 0u) {
      let c = sky.env.z;
      let s = sky.env.w;
      let rot = vec3f(dir.x * c + dir.z * s, dir.y, -dir.x * s + dir.z * c);
      let oct = oct_encode(rot) * 0.5 + 0.5;
      let rgbm = sample_level(handle, oct, 0.0);
      return vec4f(rgbm.rgb * (rgbm.a * 32.0) * sky.env.y, 1.0);
    }
    return sky_eval_analytic(0u, dir);
  }
  return sky_eval_analytic(mode, dir);
}
""" + FullscreenPass.VertexShader,
        });

    private static readonly GpuBlendComponent Over = new(
        GpuBlendOperation.Add,
        GpuBlendFactor.One,
        GpuBlendFactor.OneMinusSrcAlpha);

    private sealed class HdriSkyResources(
        IGpuBindGroupLayout group0Layout,
        IGpuPipelineLayout pipeLayout,
        CachedPipeline<IGpuRenderPipeline> pipeline) : IDisposable
    {
        private int _disposed;
        public IGpuBindGroupLayout Group0Layout { get; } = group0Layout;
        public IGpuPipelineLayout PipeLayout { get; } = pipeLayout;
        public CachedPipeline<IGpuRenderPipeline> Pipeline { get; } = pipeline;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            PipeLayout.Dispose();
            Group0Layout.Dispose();
        }
    }

    private static readonly SharedKey<HdriSkyResources, TexturePages> HdriKey = new(CreateHdriResources);

    private static HdriSkyResources CreateHdriResources(GpuSession session, TexturePages pages)
    {
        var device = session.Device;
        var group0Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.sky.g0",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Fragment, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 1, Visibility = GpuShaderStage.Fragment, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth, ViewDimension = GpuTextureViewDimension.D2 } },
                new() { Binding = 2, Visibility = GpuShaderStage.Fragment, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D2Array } },
                new() { Binding = 3, Visibility = GpuShaderStage.Fragment, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering } },
            ],
        });
        var pipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.sky.layout",
            BindGroupLayouts = [group0Layout, pages.Layout],
        });
        var libs = new ShaderLibraries();
        libs.Add(pages.Library);
        libs.Add(HdriSkyLibrary);
        var pipeline = session.Pipelines.Render(
            $"{FeatureId}/hdri/{session.Tier}",
            new RenderPipelineRequest(
                () => libs.Link("icicle_sky", session.Tier, device.Features),
                new RenderPipelineState
                {
                    Label = $"{FeatureId}/hdri",
                    Layout = pipeLayout,
                    Vertex = new VertexStageState { EntryPoint = "vs" },
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets =
                        [
                            new GpuColorTargetState
                            {
                                Format = GpuTextureFormat.Rgba16Float,
                                Blend = new GpuBlendState { Color = Over, Alpha = Over },
                            },
                        ],
                    },
                }));
        return new HdriSkyResources(group0Layout, pipeLayout, pipeline);
    }

    public static IViewFeature Create(GpuSession session, IFrameInputs frame, Func<Renderer?>? getRenderer = null) =>
        new DelegateViewFeature(
            FeatureId,
            after: ["icicle.opaque", "icicle.visResolve", "icicle.outline", "icicle.visOutline"],
            before: ["icicle.upscale", "icicle.tonemap"],
            setup: (graph, context) =>
            {
                var sky = frame.Sky;
                var postDisabled = context.Options.TryGetValue("postProcess", out var pp) && pp is false;
                var post = postDisabled ? null : frame.PostProcess;
                var view = CameraView.FromContext(context);
                var hasFroxels = graph.TryPublished<GraphTexture>(PublishedResources.FogVolume) is not null;
                var fog = FogUniform.Of(view, post, hasFroxels ? post!.VolumetricFogDistance : 0f);
                if (sky is null && fog is { Mode: 0u, VolumeRange: 0f }) return;

                var color = graph.TryPublished<GraphTexture>(PublishedResources.SceneColor);
                var depth = graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth);
                if (color is null || depth is null) return;

                var invProj = view.Projection.Length == 16
                    ? ViewMath.Invert(view.Projection)
                    : ViewMath.Identity4x4;

                var renderer = getRenderer?.Invoke();
                uint envHandle = 0u;
                float envIntensity = sky?.AmbientIntensity ?? 1f;
                float envRotCos = 1f;
                float envRotSin = 0f;
                var useHdriPipeline = false;

                float modeNum;
                if (sky is null)
                {
                    modeNum = 4f;
                }
                else if (sky.Mode == SkyMode.Hdri)
                {
                    if (renderer is not null && sky.ResolvedEnvMap is not null)
                    {
                        var envCache = EnvMapCache.ForSession(session, renderer.Pages, renderer.Textures);
                        (envHandle, _, envIntensity) = envCache.Resolve(sky, frame.Lighting);
                        (envRotSin, envRotCos) = MathF.SinCos(sky.EnvRotation);
                        modeNum = 3f;
                        useHdriPipeline = true;
                    }
                    else
                    {
                        // Missing or still-loading envMap falls back gracefully to procedural sky.
                        modeNum = 0f;
                    }
                }
                else
                {
                    modeNum = sky.Mode switch
                    {
                        SkyMode.Solid => 2f,
                        SkyMode.Gradient => 1f,
                        _ => 0f,
                    };
                }

                var sun = frame.Lighting.SunDirection;
                var sLen = MathF.Sqrt(sun[0] * sun[0] + sun[1] * sun[1] + sun[2] * sun[2]);
                if (sLen <= 0f) sLen = 1f;

                const int fogAt = 72;
                Span<float> data = stackalloc float[fogAt + FogUniform.Words];
                data.Clear();
                ViewMath.FromAffine(view.Transform).AsSpan().CopyTo(data);
                invProj.AsSpan().CopyTo(data.Slice(16));
                data[32] = sky?.ZenithColor[0] ?? 0f;
                data[33] = sky?.ZenithColor[1] ?? 0f;
                data[34] = sky?.ZenithColor[2] ?? 0f;
                data[35] = modeNum;
                data[36] = sky?.HorizonColor[0] ?? 0f;
                data[37] = sky?.HorizonColor[1] ?? 0f;
                data[38] = sky?.HorizonColor[2] ?? 0f;
                data[39] = sky?.SunDiscSize ?? 0.02f;
                data[40] = sky?.GroundColor[0] ?? 0f;
                data[41] = sky?.GroundColor[1] ?? 0f;
                data[42] = sky?.GroundColor[2] ?? 0f;
                data[43] = sky?.SunDiscIntensity ?? 0f;
                data[44] = sun[0] / sLen;
                data[45] = sun[1] / sLen;
                data[46] = sun[2] / sLen;
                data[48] = frame.Lighting.SunColor[0];
                data[49] = frame.Lighting.SunColor[1];
                data[50] = frame.Lighting.SunColor[2];
                if (sky is not null)
                {
                    EnvMapCache.SunTintFromColor(new(frame.Lighting.SunColor)).CopyTo(data[52..]);
                    data[55] = sky.SunHaloIntensity;
                    sky.CloudColor.CopyTo(data[56..]);
                    data[59] = sky.CloudCover;
                    SkyGradient.ShadeOf(sky).CopyTo(data[60..]);
                    // Two clouds to each CloudSize, 1000 meters up.
                    var perMeter = 2f / MathF.Max(sky.CloudSize, 1f);
                    data[63] = 1000f * perMeter;
                    (sky.CloudDrift * frame.Time * perMeter).CopyTo(data[64..]);
                }
                data[68] = BitConverter.UInt32BitsToSingle(envHandle);
                data[69] = envIntensity;
                data[70] = envRotCos;
                data[71] = envRotSin;
                MemoryMarshal.Write(MemoryMarshal.AsBytes(data[fogAt..]), fog);

                var uniforms = graph.UploadBuffer<float>("icicle.sky.uniforms", data);
                var froxels = VolumetricFog.Froxels(graph, session);

                if (useHdriPipeline && renderer is not null)
                {
                    var pages = renderer.Pages;
                    var res = session.Shared(HdriKey, pages);
                    var tableBuf = graph.TryPublished<GraphBuffer>(PublishedResources.TexturePages)
                        ?? graph.ImportBuffer("icicle.sky.textureTable", renderer.Textures.Upload(session));
                    var depthTex = depth.Value;
                    graph.RasterPass(
                        "sky",
                        new RasterPassDeclaration
                        {
                            Color = [color.Value],
                            Reads =
                            [
                                GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                                GraphAccess.Read(depthTex, GraphTextureUsage.Sampled),
                                froxels.Access!.Value,
                                GraphAccess.Read(tableBuf, GraphBufferUsage.Storage),
                            ],
                        },
                        (pass, r) =>
                        {
                            var pipe = res.Pipeline.Pipeline;
                            if (pipe is null) return;
                            pass.SetPipeline(pipe);
                            pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                            {
                                Label = "icicle.sky.bg0",
                                Layout = res.Group0Layout,
                                Entries =
                                [
                                    GpuBindGroupEntry.FromBuffer(0, r.Buffer(uniforms)),
                                    GpuBindGroupEntry.FromTextureView(1, r.TrackTransient(r.Texture(depthTex).CreateView())),
                                    froxels.Entry(r, 2),
                                    GpuBindGroupEntry.FromSampler(3, CompositeFeature.LinearSampler(session)),
                                ],
                            })));
                            pass.SetBindGroup(1, pages.GetBindGroup(r.Buffer(tableBuf)));
                            pass.Draw(3);
                        });
                    return;
                }

                FullscreenPass.Add(graph, session, new FullscreenPassSpec
                {
                    Name = "sky",
                    Key = FeatureId,
                    Shader = static () => StandaloneSkyShader,
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets =
                        [
                            new GpuColorTargetState
                            {
                                Format = GpuTextureFormat.Rgba16Float,
                                Blend = new GpuBlendState { Color = Over, Alpha = Over },
                            },
                        ],
                    },
                    Color = [color.Value],
                    Bindings = new Dictionary<uint, PassBinding>
                    {
                        [0] = GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(depth.Value, GraphTextureUsage.Sampled),
                        [2] = froxels,
                        [3] = PassBinding.Of(CompositeFeature.LinearSampler(session)),
                    },
                });
            });
}
