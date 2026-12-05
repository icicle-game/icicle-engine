using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Features;

/// <summary>Configuration for <see cref="ScreenSpaceLineFeature"/> (<c>icicle.screen_space_lines</c>).</summary>
public sealed record ScreenSpaceLineSettings
{
    public bool Enabled { get; init; }
    public float DepthThreshold { get; init; } = 0.002f;
    public float NormalThreshold { get; init; } = 0.35f;
    public float Thickness { get; init; } = 1f;
    public float[] Color { get; init; } = [0.05f, 0.05f, 0.08f, 1f];
}

/// <summary>
/// Optional post-opaque NPR contour detection pass (<c>icicle.screen_space_lines</c>) using Sobel gradients
/// over Reversed-Z <c>icicle.sceneDepth</c> and view-space <c>icicle.sceneNormal</c>. Adds zero passes unless enabled.
/// </summary>
public static class ScreenSpaceLineFeature
{
    public const string FeatureId = "icicle.screen_space_lines";

    public static ResourceDefinition SettingsResource { get; } =
        ResourceDefinition.DefineObject<ScreenSpaceLineSettings>("icicle.ScreenSpaceLines", state: false);

    private static readonly ShaderSource Shader = ShaderSource.RawShader(
        FeatureId,
        """
struct LineParams {
  color: vec4f,
  // x = depthThreshold, y = normalThreshold, z = thickness (texels), w = unused
  params: vec4f,
}

@group(0) @binding(0) var<uniform> line: LineParams;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var scene_normal: texture_2d<f32>;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let dims = vec2i(textureDimensions(scene_depth));
  let max_p = dims - vec2i(1);
  let p = clamp(vec2i(in.uv * vec2f(dims)), vec2i(0), max_p);
  let step = max(1, i32(round(line.params.z)));

  let dc = textureLoad(scene_depth, p, 0);
  let dl = textureLoad(scene_depth, clamp(p + vec2i(-step, 0), vec2i(0), max_p), 0);
  let dr = textureLoad(scene_depth, clamp(p + vec2i( step, 0), vec2i(0), max_p), 0);
  let du = textureLoad(scene_depth, clamp(p + vec2i(0, -step), vec2i(0), max_p), 0);
  let dd = textureLoad(scene_depth, clamp(p + vec2i(0,  step), vec2i(0), max_p), 0);
  let depth_edge = max(abs(dl - dr), abs(du - dd));

  let nl = textureLoad(scene_normal, clamp(p + vec2i(-step, 0), vec2i(0), max_p), 0).xyz;
  let nr = textureLoad(scene_normal, clamp(p + vec2i( step, 0), vec2i(0), max_p), 0).xyz;
  let nu = textureLoad(scene_normal, clamp(p + vec2i(0, -step), vec2i(0), max_p), 0).xyz;
  let nd = textureLoad(scene_normal, clamp(p + vec2i(0,  step), vec2i(0), max_p), 0).xyz;
  let normal_edge = max(length(nl - nr), length(nu - nd));

  let has_geom = dc > 0.0 || dl > 0.0 || dr > 0.0 || du > 0.0 || dd > 0.0;
  let de = smoothstep(line.params.x * 0.5, line.params.x, depth_edge);
  let ne = select(0.0, smoothstep(line.params.y * 0.5, line.params.y, normal_edge), dc > 0.0);
  let edge = max(de, ne);
  if (!has_geom || edge <= 0.001) { discard; }
  let a = edge * line.color.a;
  return vec4f(line.color.rgb * a, a);
}
""" + FullscreenPass.VertexShader, trusted: true);

    private static readonly GpuBlendComponent Over = new(
        GpuBlendOperation.Add,
        GpuBlendFactor.One,
        GpuBlendFactor.OneMinusSrcAlpha);

    public static IViewFeature Create(GpuSession session, World world) =>
        new DelegateViewFeature(
            FeatureId,
            after: ["icicle.opaque", "icicle.outline"],
            before: ["icicle.sky", "icicle.tonemap"],
            setup: (graph, _) =>
            {
                var settings = world.GetObjectResource<ScreenSpaceLineSettings>(SettingsResource);
                if (settings is null || !settings.Enabled) return;
                var color = graph.TryPublished<GraphTexture>(PublishedResources.SceneColor);
                var depth = graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth);
                var normal = graph.TryPublished<GraphTexture>(PublishedResources.SceneNormal);
                if (color is null || depth is null || normal is null) return;

                var c = settings.Color;
                Span<float> data = stackalloc float[8]
                {
                    c.Length > 0 ? c[0] : 0f,
                    c.Length > 1 ? c[1] : 0f,
                    c.Length > 2 ? c[2] : 0f,
                    c.Length > 3 ? c[3] : 1f,
                    settings.DepthThreshold,
                    settings.NormalThreshold,
                    Math.Max(1f, settings.Thickness),
                    0f,
                };
                var uniforms = graph.UploadBuffer<float>("icicle.lines.uniforms", data);
                FullscreenPass.Add(graph, session, new FullscreenPassSpec
                {
                    Name = "screenSpaceLines",
                    Key = FeatureId,
                    Shader = static () => Shader,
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
                        [2] = GraphAccess.Read(normal.Value, GraphTextureUsage.Sampled),
                    },
                });
            });
}
