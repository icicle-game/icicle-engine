using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.Features;

/// <summary>
/// <c>icicle.sky</c>: pre-upscale HDR atmosphere pass at render resolution on <c>icicle.sceneColor</c> +
/// <c>icicle.sceneDepth</c>. Draws procedural/gradient/solid/HDRI sky onto background pixels (<c>depth == 0.0</c>)
/// and blends linear/exp2 distance fog onto opaque geometry pixels (<c>depth &gt; 0.0</c>).
/// Adds zero passes when neither is active.
/// </summary>
public static class SkyFeature
{
    public const string FeatureId = "icicle.sky";

    private const string SkyCommonShaderBody = """
struct SkyUniforms {
  inv_view_proj: mat4x4f,
  inv_proj: mat4x4f,
  zenith_mode: vec4f,      // rgb = zenithColor, w = mode (0=procedural, 1=gradient, 2=solid, 3=hdri, 4=disabled)
  horizon_size: vec4f,     // rgb = horizonColor, w = sunDiscSize (radians)
  ground_intensity: vec4f, // rgb = groundColor, w = sunDiscIntensity
  sun_dir_fog_mode: vec4f, // xyz = normalized sunDir, w = fogMode (0=none, 1=linear, 2=exp2)
  fog_color_start: vec4f,  // rgb = fogColor, w = fogStart
  fog_params: vec4f,       // x = fogEnd, y = fogDensity, z = envRotCos, w = envRotSin
  env_info: vec4f,         // x = bitcast<f32>(envHandle), y = envIntensity, zw = unused
}

@group(0) @binding(0) var<uniform> sky: SkyUniforms;
@group(0) @binding(1) var scene_depth: texture_depth_2d;

fn sky_eval_fog(uv: vec2f, depth: f32) -> vec4f {
  let fog_mode = u32(sky.sun_dir_fog_mode.w + 0.5);
  if (fog_mode == 0u) { discard; }
  let ndc = vec2f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
  let vp = sky.inv_proj * vec4f(ndc, depth, 1.0);
  let dist = length(vp.xyz / vp.w);
  var factor = 0.0;
  if (fog_mode == 1u) {
    factor = saturate((dist - sky.fog_color_start.w) / max(sky.fog_params.x - sky.fog_color_start.w, 1e-4));
  } else {
    let fd = dist * sky.fog_params.y;
    factor = 1.0 - exp(-(fd * fd));
  }
  return vec4f(sky.fog_color_start.rgb * factor, factor);
}

fn sky_ray_dir(uv: vec2f) -> vec3f {
  let ndc = vec2f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
  let p_near = sky.inv_view_proj * vec4f(ndc, 1.0, 1.0);
  let p_mid = sky.inv_view_proj * vec4f(ndc, 0.5, 1.0);
  return normalize(p_mid.xyz / p_mid.w - p_near.xyz / p_near.w);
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
  if (mode == 0u) {
    let sun_dir = normalize(sky.sun_dir_fog_mode.xyz);
    let cos_angle = dot(dir, sun_dir);
    let angle = acos(clamp(cos_angle, -1.0, 1.0));
    let sun_radius = max(sky.horizon_size.w, 1e-4);
    let sun_intensity = sky.ground_intensity.w;
    let halo = pow(saturate(cos_angle), 24.0) * 0.35 + pow(saturate(cos_angle), 256.0) * 0.8;
    let horizon_fade = smoothstep(-0.05, 0.05, dir.y);
    let disc = (1.0 - smoothstep(sun_radius * 0.85, sun_radius * 1.15, angle)) * sun_intensity;
    let sun_tint = vec3f(1.0, 0.96, 0.88);
    col += sun_tint * (halo + disc) * horizon_fade;
  }
  return vec4f(col, 1.0);
}
""";

    private static readonly ShaderSource StandaloneSkyShader = ShaderSource.RawShader(
        FeatureId,
        SkyCommonShaderBody + """

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let dims = vec2f(textureDimensions(scene_depth));
  let px = min(vec2u(in.uv * dims), textureDimensions(scene_depth) - vec2u(1u));
  let depth = textureLoad(scene_depth, px, 0);
  if (depth > 0.0) { return sky_eval_fog(in.uv, depth); }
  let mode = u32(sky.zenith_mode.w + 0.5);
  if (mode >= 4u) { discard; }
  return sky_eval_analytic(select(mode, 0u, mode == 3u), sky_ray_dir(in.uv));
}
""" + FullscreenPass.VertexShader);

    private static readonly ShaderLibrary HdriSkyLibrary = new(
        "icicle_sky",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = "import icicle_texture::sample_level;\n" + DdgiBinding.OctEncodeWesl + "\n" + SkyCommonShaderBody + """

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let dims = vec2f(textureDimensions(scene_depth));
  let px = min(vec2u(in.uv * dims), textureDimensions(scene_depth) - vec2u(1u));
  let depth = textureLoad(scene_depth, px, 0);
  if (depth > 0.0) { return sky_eval_fog(in.uv, depth); }

  let mode = u32(sky.zenith_mode.w + 0.5);
  if (mode >= 4u) { discard; }
  if (mode == 2u) { return vec4f(sky.horizon_size.rgb, 1.0); }

  let dir = sky_ray_dir(in.uv);
  if (mode == 3u) {
    let handle = bitcast<u32>(sky.env_info.x);
    if (handle != 0u) {
      let c = sky.fog_params.z;
      let s = sky.fog_params.w;
      let rot = vec3f(dir.x * c + dir.z * s, dir.y, -dir.x * s + dir.z * c);
      let oct = oct_encode(rot) * 0.5 + 0.5;
      let rgbm = sample_level(handle, oct, 0.0);
      return vec4f(rgbm.rgb * (rgbm.a * 32.0) * sky.env_info.y, 1.0);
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

    internal sealed class HdriSkyResources(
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

    private static readonly Lock HdriCacheLock = new();
    private static readonly ConditionalWeakTable<TexturePages, HdriSkyResources> HdriCache = new();

    internal static HdriSkyResources? GetHdriResources(GpuSession session, TexturePages pages)
    {
        if (session.IsDisposed) return null;
        if (HdriCache.TryGetValue(pages, out var existing))
            return existing;

        HdriSkyResources created;
        lock (HdriCacheLock)
        {
            if (HdriCache.TryGetValue(pages, out existing))
                return existing;
            if (session.IsDisposed)
                return null;
            created = CreateHdriResources(session, pages);
            HdriCache.Add(pages, created);
        }
        session.OnDispose(() =>
        {
            lock (HdriCacheLock) HdriCache.Remove(pages);
            created.Dispose();
        });
        return session.IsDisposed ? null : created;
    }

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
                var fogModeNum = post?.FogMode switch
                {
                    FogMode.Linear => 1f,
                    FogMode.Exp2 => 2f,
                    _ => 0f,
                };
                if (sky is null && fogModeNum == 0f) return;

                var color = graph.TryPublished<GraphTexture>(PublishedResources.SceneColor);
                var depth = graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth);
                if (color is null || depth is null) return;

                var view = CameraView.FromContext(context);
                var viewFromWorld = ViewMath.Invert(ViewMath.FromAffine(view.Transform));
                var clipFromWorld = ViewMath.Multiply(view.Projection, viewFromWorld);
                var invViewProj = ViewMath.Invert(clipFromWorld);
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

                Span<float> data = stackalloc float[60];
                data.Clear();
                invViewProj.AsSpan().CopyTo(data);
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
                data[47] = fogModeNum;
                data[48] = post?.FogColor[0] ?? 0f;
                data[49] = post?.FogColor[1] ?? 0f;
                data[50] = post?.FogColor[2] ?? 0f;
                data[51] = post?.FogStart ?? 20f;
                data[52] = post?.FogEnd ?? 120f;
                data[53] = post?.FogDensity ?? 0f;
                data[54] = envRotCos;
                data[55] = envRotSin;
                data[56] = BitConverter.UInt32BitsToSingle(envHandle);
                data[57] = envIntensity;

                var uniforms = graph.UploadBuffer<float>("icicle.sky.uniforms", data);

                if (useHdriPipeline && renderer is not null)
                {
                    var pages = renderer.Pages;
                    var res = GetHdriResources(session, pages);
                    if (res is null) return;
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
                    Bindings = new Dictionary<uint, FullscreenBinding>
                    {
                        [0] = GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(depth.Value, GraphTextureUsage.Sampled),
                    },
                });
            });
}
