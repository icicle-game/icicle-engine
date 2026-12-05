using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;

namespace Icicle.Render.Upscale;

/// <summary>
/// <c>icicle.motion_vectors</c>: fullscreen MRT pass producing unjittered, undilated render-pixel
/// motion vectors (<c>rg16float</c>, <c>prevPx - currPx</c>) and temporal reactivity mask (<c>r8unorm</c>)
/// for both <c>icicle.forwardPlus</c> and <c>icicle.visibilityBuffer</c>.
/// </summary>
public static class MotionVectorsFeature
{
    public const string FeatureId = "icicle.motion_vectors";
    private const int UniformBytes = 160;

    private static readonly string MotionVectorsWesl = """
import icicle_instance_pool::{Instance, instance_deformed};
import icicle_material_table::header;

struct MotionParams {
  world_from_curr_clip: mat4x4f,
  prev_clip_from_world: mat4x4f,
  render_size_jitter: vec4f,
  flags: vec4u,
}

@group(0) @binding(0) var<uniform> params: MotionParams;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var scene_id: texture_2d<u32>;
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
@group(0) @binding(4) var<storage, read> prev_worlds: array<mat3x4f>;

struct MotionOut {
  @location(0) motion: vec4f,
  @location(1) reactive: vec4f,
}

fn invert_affine_point(world_pos: vec3f, w: mat3x4f) -> vec3f {
  let r0 = w[0].xyz;
  let r1 = w[1].xyz;
  let r2 = w[2].xyz;
  let p = world_pos - vec3f(w[0].w, w[1].w, w[2].w);
  let c0 = cross(r1, r2);
  let c1 = cross(r2, r0);
  let c2 = cross(r0, r1);
  let det = dot(r0, c0);
  if (abs(det) <= 1e-12) {
    return vec3f(0.0);
  }
  return (c0 * p.x + c1 * p.y + c2 * p.z) / det;
}

@fragment fn fs(@builtin(position) position: vec4f) -> MotionOut {
  let pixel = vec2i(position.xy);
  let rw = params.render_size_jitter.x;
  let rh = params.render_size_jitter.y;
  let jitter = params.render_size_jitter.zw;

  let depth = textureLoad(scene_depth, pixel, 0);
  let id = textureLoad(scene_id, pixel, 0).r;

  var reactive = 0.0;
  let valid_instance = id != 0u && (id & 0x80000000u) == 0u;
  var slot = 0u;
  if (valid_instance) {
    slot = id - 1u;
    if (slot < arrayLength(&instances)) {
      let inst = instances[slot];
      let mat_h = header(inst.material);
      if (mat_h.reactive) {
        reactive = 1.0;
      }
      if ((inst.flags & instance_deformed) != 0u) {
        reactive = max(reactive, 0.6);
      }
    }
  }

  if (params.flags.x == 0u) {
    return MotionOut(vec4f(0.0, 0.0, 0.0, 0.0), vec4f(reactive, 0.0, 0.0, 1.0));
  }

  let curr_px = position.xy;
  let curr_unjittered_px = curr_px - jitter;
  let curr_ndc = vec2f((curr_px.x / rw) * 2.0 - 1.0, 1.0 - (curr_px.y / rh) * 2.0);

  var prev_clip: vec4f;
  if (depth <= 0.0) {
    let near_h = params.world_from_curr_clip * vec4f(curr_ndc, 1.0, 1.0);
    let mid_h = params.world_from_curr_clip * vec4f(curr_ndc, 0.5, 1.0);
    let dir = (mid_h.xyz / mid_h.w) - (near_h.xyz / near_h.w);
    prev_clip = params.prev_clip_from_world * vec4f(dir, 0.0);
  } else {
    let curr_h = params.world_from_curr_clip * vec4f(curr_ndc, depth, 1.0);
    let world_pos = curr_h.xyz / curr_h.w;
    var prev_world_pos = world_pos;
    if (valid_instance && slot < arrayLength(&instances) && slot < arrayLength(&prev_worlds)) {
      let inst = instances[slot];
      let local = invert_affine_point(world_pos, inst.world);
      prev_world_pos = vec4f(local, 1.0) * prev_worlds[slot];
    }
    prev_clip = params.prev_clip_from_world * vec4f(prev_world_pos, 1.0);
  }

  var mv = vec2f(0.0);
  if (abs(prev_clip.w) > 1e-6) {
    let prev_ndc = prev_clip.xy / prev_clip.w;
    let prev_px = vec2f((prev_ndc.x * 0.5 + 0.5) * rw, (0.5 - prev_ndc.y * 0.5) * rh);
    mv = prev_px - curr_unjittered_px;
  }

  return MotionOut(vec4f(mv, 0.0, 0.0), vec4f(reactive, 0.0, 0.0, 1.0));
}
""" + FullscreenPass.VertexShader;

    private static readonly Lazy<ShaderLibraries> Libraries = new(static () =>
    {
        var libs = new ShaderLibraries();
        libs.Add(InstancePool.Library);
        libs.Add(MaterialTable.Library);
        libs.Add(ShaderLibrary.GetOrAdd("icicle_motion_vectors", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./motion.wesl"] = MotionVectorsWesl,
        }, trusted: true));
        return libs;
    });

    private static readonly IReadOnlyDictionary<string, int> LinkConstants =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["materials_group"] = 0,
            ["materials_binding"] = 5,
        };

    public static ShaderSource LinkShader(CapabilityTier tier, IReadOnlySet<string> features) =>
        Libraries.Value.Link("icicle_motion_vectors::motion", tier, features, null, LinkConstants);

    public static IViewFeature Create(GpuSession session, Func<string, ViewMode> modeOf)
    {
        return new DelegateViewFeature(
            FeatureId,
            after:
            [
                "icicle.opaque",
                "icicle.outline",
                "icicle.visResolve",
                "icicle.visOutline",
                "icicle.transparent2d",
            ],
            before: ["icicle.particles.render", "icicle.upscale", "icicle.tonemap"],
            publishes: [PublishedResources.MotionVectors, PublishedResources.ReactiveMask],
            setup: (graph, context) =>
            {
                var view = CameraView.FromContext(context);
                var mode = modeOf(view.Id);
                var forceMv = context.Options.TryGetValue("motionVectors", out var opt) && opt is true;
                var needsMotion =
                    (view.Upscaling?.Temporal ?? false) ||
                    (view.Upscaling is not null && view.Upscaling.Backend != Core.UpscaleKind.WgslFsr1) ||
                    mode is ViewMode.MotionVectors or ViewMode.ReactiveMask ||
                    forceMv;
                if (!needsMotion) return;

                var sceneDepth = graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth);
                var sceneId = graph.TryPublished<GraphTexture>(PublishedResources.SceneId);
                var instances = graph.TryPublished<GraphBuffer>(PublishedResources.InstancePool);
                var prevWorlds = graph.TryPublished<GraphBuffer>(PublishedResources.PrevWorlds);
                var materials = graph.TryPublished<GraphBuffer>(PublishedResources.Materials);
                if (sceneDepth is null || sceneId is null || instances is null || prevWorlds is null || materials is null)
                    return;

                var (rw, rh) = view.RenderSize ?? ((uint)view.Viewport.Width, (uint)view.Viewport.Height);
                uint[] size = [rw, rh];
                var motionVectors = graph.CreateTexture(PublishedResources.MotionVectors, new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.Rg16Float,
                    Size = size,
                    ClearColor = new GpuColor(0, 0, 0, 0),
                });
                var reactiveMask = graph.CreateTexture(PublishedResources.ReactiveMask, new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.R8Unorm,
                    Size = size,
                    ClearColor = new GpuColor(0, 0, 0, 0),
                });

                var currViewFromWorld = ViewMath.Invert(ViewMath.FromAffine(view.Transform));
                var currProj = view.JitteredProjection ?? view.Projection;
                var currClipFromWorld = ViewMath.Multiply(currProj, currViewFromWorld);
                var worldFromCurrClip = ViewMath.Invert(currClipFromWorld);

                var hasPrev = view.PrevTransform is { Length: >= 12 } && view.PrevProjection is { Length: >= 16 };
                var prevClipFromWorld = hasPrev
                    ? ViewMath.Multiply(view.PrevProjection!, ViewMath.Invert(ViewMath.FromAffine(view.PrevTransform!)))
                    : ViewMath.Multiply(view.Projection, currViewFromWorld);

                var bytes = new byte[UniformBytes];
                var floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
                var uints = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
                worldFromCurrClip.CopyTo(floats);
                prevClipFromWorld.CopyTo(floats[16..]);
                floats[32] = rw;
                floats[33] = rh;
                floats[34] = view.JitterPx?.X ?? 0f;
                floats[35] = view.JitterPx?.Y ?? 0f;
                uints[36] = hasPrev ? 1u : 0u;

                FullscreenPass.Add(graph, session, new FullscreenPassSpec
                {
                    Name = "motionVectors",
                    Key = $"{FeatureId}/{session.Tier}",
                    Shader = () => LinkShader(session.Tier, session.Device.Features),
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets =
                        [
                            new GpuColorTargetState { Format = GpuTextureFormat.Rg16Float },
                            new GpuColorTargetState { Format = GpuTextureFormat.R8Unorm },
                        ],
                    },
                    Color = [motionVectors, reactiveMask],
                    Bindings = new Dictionary<uint, FullscreenBinding>
                    {
                        [0] = GraphAccess.Read(graph.UploadBuffer("motionVectorsParams", bytes), GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(sceneDepth.Value, GraphTextureUsage.Sampled),
                        [2] = GraphAccess.Read(sceneId.Value, GraphTextureUsage.Sampled),
                        [3] = GraphAccess.Read(instances.Value, GraphBufferUsage.Storage),
                        [4] = GraphAccess.Read(prevWorlds.Value, GraphBufferUsage.Storage),
                        [5] = GraphAccess.Read(materials.Value, GraphBufferUsage.Storage),
                    },
                });

                graph.Publish(PublishedResources.MotionVectors, motionVectors);
                graph.Publish(PublishedResources.ReactiveMask, reactiveMask);
            });
    }
}
