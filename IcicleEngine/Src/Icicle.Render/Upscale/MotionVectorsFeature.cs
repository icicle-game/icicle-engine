using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Deform;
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
/// for both <c>icicle.forwardPlus</c> and <c>icicle.visibilityBuffer</c>, followed by a depth-equal
/// deformed-instance raster pass when deformed entities are active.
/// </summary>
public static class MotionVectorsFeature
{
    public const string FeatureId = "icicle.motion_vectors";
    private const int UniformBytes = 160;
    private const int DeformUniformBytes = 224;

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

    private const string DeformMotionWesl = """
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position};
import icicle_instance_pool::Instance;
import icicle_material_table::header;

struct DeformMotionParams {
  curr_clip_from_world: mat4x4f,
  curr_unjittered_clip_from_world: mat4x4f,
  prev_clip_from_world: mat4x4f,
  render_size: vec4f,
  flags: vec4u,
}

struct DeformClusterDraw {
  slot: u32,
  cluster_idx: u32,
  prev_base: u32,
  flags: u32,
}

@group(0) @binding(0) var<uniform> params: DeformMotionParams;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(3) var<storage, read> prev_worlds: array<mat3x4f>;
@group(0) @binding(5) var<storage, read> prev_positions: array<u32>;
@group(0) @binding(6) var<storage, read> draws: array<DeformClusterDraw>;

struct DeformVaryings {
  @builtin(position) @invariant clip: vec4f,
  @location(0) curr_unjittered_clip: vec4f,
  @location(1) prev_clip: vec4f,
  @location(2) @interpolate(flat) material: u32,
  @location(3) @interpolate(flat) has_prev: u32,
}

struct MotionOut {
  @location(0) motion: vec4f,
  @location(1) reactive: vec4f,
}

@vertex fn vs(@builtin(vertex_index) vertex_index: u32, @builtin(instance_index) instance_index: u32) -> DeformVaryings {
  var out: DeformVaryings;
  let draw = draws[instance_index];
  let c = cluster(draw.cluster_idx);
  if (vertex_index / 3u >= c.triangle_count) { return out; }
  let inst = instances[draw.slot];
  let corner = cluster_vertex(c, vertex_index);
  let vbases = vertex_bases(draw.cluster_idx, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let deformed = vbases.x + corner;
  let curr_world = vec4f(position(deformed), 1.0) * inst.world;
  out.clip = params.curr_clip_from_world * vec4f(curr_world, 1.0);
  out.curr_unjittered_clip = params.curr_unjittered_clip_from_world * vec4f(curr_world, 1.0);
  let prev_v = draw.prev_base + corner;
  let prev_local = vec3f(
    bitcast<f32>(prev_positions[3u * prev_v]),
    bitcast<f32>(prev_positions[3u * prev_v + 1u]),
    bitcast<f32>(prev_positions[3u * prev_v + 2u]),
  );
  let prev_world = vec4f(prev_local, 1.0) * prev_worlds[draw.slot];
  out.prev_clip = params.prev_clip_from_world * vec4f(prev_world, 1.0);
  out.material = inst.material;
  out.has_prev = draw.flags & 1u;
  return out;
}

@fragment fn fs(in: DeformVaryings) -> MotionOut {
  let mat_h = header(in.material);
  var reactive = select(0.0, 1.0, mat_h.reactive || in.has_prev == 0u);
  if (params.flags.x == 0u) {
    return MotionOut(vec4f(0.0, 0.0, 0.0, 0.0), vec4f(reactive, 0.0, 0.0, 1.0));
  }
  var mv = vec2f(0.0);
  if (in.curr_unjittered_clip.w > 1e-6 && in.prev_clip.w > 1e-6) {
    let rw = params.render_size.x;
    let rh = params.render_size.y;
    let curr_ndc = in.curr_unjittered_clip.xy / in.curr_unjittered_clip.w;
    let curr_px = vec2f((curr_ndc.x * 0.5 + 0.5) * rw, (0.5 - curr_ndc.y * 0.5) * rh);
    let prev_ndc = in.prev_clip.xy / in.prev_clip.w;
    let prev_px = vec2f((prev_ndc.x * 0.5 + 0.5) * rw, (0.5 - prev_ndc.y * 0.5) * rh);
    mv = prev_px - curr_px;
  } else {
    reactive = 1.0;
  }
  return MotionOut(vec4f(mv, 0.0, 0.0), vec4f(reactive, 0.0, 0.0, 1.0));
}
""";

    private static readonly Lazy<ShaderLibraries> Libraries = new(static () =>
    {
        var libs = new ShaderLibraries();
        libs.Add(GeometryPool.Library);
        libs.Add(InstancePool.Library);
        libs.Add(MaterialTable.Library);
        libs.Add(ShaderLibrary.GetOrAdd("icicle_motion_vectors", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./motion.wesl"] = MotionVectorsWesl,
            ["./deform_motion.wesl"] = DeformMotionWesl,
        }));
        return libs;
    });

    private static readonly IReadOnlyDictionary<string, int> LinkConstants =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["materials_group"] = 0,
            ["materials_binding"] = 5,
        };

    private static readonly IReadOnlyDictionary<string, int> DeformLinkConstants =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["geometry_group"] = 0,
            ["geometry_binding"] = 1,
            ["materials_group"] = 0,
            ["materials_binding"] = 4,
        };

    public static ShaderSource LinkShader(CapabilityTier tier, IReadOnlySet<string> features) =>
        Libraries.Value.Link("icicle_motion_vectors::motion", tier, features, null, LinkConstants);

    public static ShaderSource LinkDeformShader(CapabilityTier tier, IReadOnlySet<string> features) =>
        Libraries.Value.Link("icicle_motion_vectors::deform_motion", tier, features, null, DeformLinkConstants);

    public static IViewFeature Create(
        GpuSession session,
        IFrameInputs? frame,
        Func<string, ViewMode> modeOf,
        Func<Deformer?>? deformerOf = null)
    {
        var deformedDraws = new List<DeformedClusterDraw>();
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
                    MotionBlur.IsOn(view, frame, context.Options, mode) ||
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
                var currUnjitteredClipFromWorld = ViewMath.Multiply(view.Projection, currViewFromWorld);
                var currClipFromWorld = view.JitteredProjection is not null
                    ? ViewMath.Multiply(view.JitteredProjection, currViewFromWorld)
                    : currUnjitteredClipFromWorld;
                var worldFromCurrClip = ViewMath.Invert(currClipFromWorld);

                var hasPrev = view.PrevTransform is { Length: >= 12 } && view.PrevProjection is { Length: >= 16 };
                var prevClipFromWorld = hasPrev
                    ? ViewMath.Multiply(view.PrevProjection!, ViewMath.Invert(ViewMath.FromAffine(view.PrevTransform!)))
                    : currUnjitteredClipFromWorld;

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
                    Bindings = new Dictionary<uint, PassBinding>
                    {
                        [0] = GraphAccess.Read(graph.UploadBuffer("motionVectorsParams", bytes), GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(sceneDepth.Value, GraphTextureUsage.Sampled),
                        [2] = GraphAccess.Read(sceneId.Value, GraphTextureUsage.Sampled),
                        [3] = GraphAccess.Read(instances.Value, GraphBufferUsage.Storage),
                        [4] = GraphAccess.Read(prevWorlds.Value, GraphBufferUsage.Storage),
                        [5] = GraphAccess.Read(materials.Value, GraphBufferUsage.Storage),
                    },
                });

                var deformer = deformerOf?.Invoke();
                var geometry = graph.TryPublished<GraphBuffer>(PublishedResources.GeometryPool);
                var prevDeformPositions = graph.TryPublished<GraphBuffer>(PublishedResources.PrevDeformPositions);
                if (deformer is not null && geometry is not null && prevDeformPositions is not null)
                {
                    deformer.CollectDeformedDraws(deformedDraws);
                    if (deformedDraws.Count > 0)
                    {
                        var deformBytes = new byte[DeformUniformBytes];
                        var df = MemoryMarshal.Cast<byte, float>(deformBytes.AsSpan());
                        var du = MemoryMarshal.Cast<byte, uint>(deformBytes.AsSpan());
                        currClipFromWorld.CopyTo(df);
                        currUnjitteredClipFromWorld.CopyTo(df[16..]);
                        prevClipFromWorld.CopyTo(df[32..]);
                        df[48] = rw;
                        df[49] = rh;
                        du[52] = hasPrev ? 1u : 0u;

                        var deformParams = graph.UploadBuffer("deformMotionParams", deformBytes);
                        var drawsBuf = graph.UploadBuffer<DeformedClusterDraw>(
                            "deformMotionDraws",
                            CollectionsMarshal.AsSpan(deformedDraws));
                        var drawCount = (uint)deformedDraws.Count;
                        var deformPipe = session.Pipelines.Render(
                            $"{FeatureId}.deform/{session.Tier}",
                            new RenderPipelineRequest(
                                () => LinkDeformShader(session.Tier, session.Device.Features),
                                new RenderPipelineState
                                {
                                    Label = $"{FeatureId}.deform",
                                    Layout = null,
                                    Vertex = new VertexStageState { EntryPoint = "vs" },
                                    Fragment = new FragmentStageState
                                    {
                                        EntryPoint = "fs",
                                        Targets =
                                        [
                                            new GpuColorTargetState { Format = GpuTextureFormat.Rg16Float },
                                            new GpuColorTargetState { Format = GpuTextureFormat.R8Unorm },
                                        ],
                                    },
                                    Primitive = new GpuPrimitiveState { CullMode = GpuCullMode.None },
                                    DepthStencil = new GpuDepthStencilState
                                    {
                                        Format = GpuTextureFormat.Depth32Float,
                                        DepthWriteEnabled = false,
                                        DepthCompare = GpuCompareFunction.Equal,
                                    },
                                }));

                        graph.RasterPass(
                            "deformMotion",
                            new RasterPassDeclaration
                            {
                                Color = [motionVectors, reactiveMask],
                                Depth = sceneDepth.Value,
                                DepthReadOnly = true,
                                Reads =
                                [
                                    GraphAccess.Read(deformParams, GraphBufferUsage.Uniform),
                                    GraphAccess.Read(geometry.Value, GraphBufferUsage.Storage),
                                    GraphAccess.Read(instances.Value, GraphBufferUsage.Storage),
                                    GraphAccess.Read(prevWorlds.Value, GraphBufferUsage.Storage),
                                    GraphAccess.Read(materials.Value, GraphBufferUsage.Storage),
                                    GraphAccess.Read(prevDeformPositions.Value, GraphBufferUsage.Storage),
                                    GraphAccess.Read(drawsBuf, GraphBufferUsage.Storage),
                                ],
                            },
                            (pass, r) =>
                            {
                                var pipeline = deformPipe.Pipeline;
                                if (pipeline is null) return;
                                pass.SetPipeline(pipeline);
                                pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                                {
                                    Layout = pipeline.GetBindGroupLayout(0),
                                    Entries =
                                    [
                                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(deformParams)),
                                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(geometry.Value)),
                                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(instances.Value)),
                                        GpuBindGroupEntry.FromBuffer(3, r.Buffer(prevWorlds.Value)),
                                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(materials.Value)),
                                        GpuBindGroupEntry.FromBuffer(5, r.Buffer(prevDeformPositions.Value)),
                                        GpuBindGroupEntry.FromBuffer(6, r.Buffer(drawsBuf)),
                                    ],
                                })));
                                pass.Draw(ClusterCuller.VerticesPerCluster, drawCount);
                            });
                    }
                }

                graph.Publish(PublishedResources.MotionVectors, motionVectors);
                graph.Publish(PublishedResources.ReactiveMask, reactiveMask);
            });
    }
}
