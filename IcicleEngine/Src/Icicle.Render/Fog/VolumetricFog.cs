using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Shaders;

namespace Icicle.Render.Fog;

/// <summary>
/// <c>icicle.volumetricFog</c>: the light that lit and shaded fog sends to the eye. The View's frustum is cut into froxels;
/// each holds the light added and the part hidden between the eye and its far end, which whatever draws into the fog looks up.
/// Every frame stands alone, so a still picture stays still. Adds no pass when it is off.
/// </summary>
public static class VolumetricFog
{
    public const string FeatureId = "icicle.volumetricFog";

    /// <summary>Froxels are this many pixels wide, wider in a View that would have more than <see cref="MostTiles"/> of them.</summary>
    private const uint TilePixels = 8;
    private const uint MostTiles = 160;

    private static readonly ShaderLibrary Library = new(
        "icicle_volumetric_fog",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = """
import icicle_view::{View, hard_sun_shadow, fog_phase, fog_height_depth, fog_height, fog_slices};
import icicle::shading::{light_directional, light_point};
import icicle::light::{GpuLight, LightBuffer, light_kind, arriving};

struct Froxels {
  world_from_view: mat4x4f,
  inv_proj: mat4x4f,
  volume_count: u32,
}

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var<uniform> froxels: Froxels;
@group(0) @binding(2) var shadow_map: texture_depth_2d_array;
@group(0) @binding(3) var shadow_sampler: sampler_comparison;
@group(0) @binding(4) var<storage, read> scene_lights: LightBuffer;
@group(0) @binding(5) var<uniform> local_shadows: LocalShadowUniforms;
@group(0) @binding(6) var volume: texture_storage_2d_array<rgba16float, write>;
@group(0) @binding(7) var<storage, read> fog_volumes: array<FogVolume>;
@group(0) @binding(8) var shadow_pages: texture_2d<u32>;

""" + FogVolumes.Wesl + LocalShadowAtlas.Wesl + """

const samples = 4u;
// Where in a tile each sample of a slice looks through it.
const spots = array<vec2f, samples>(vec2f(-0.125, -0.375), vec2f(0.375, -0.125), vec2f(-0.375, 0.125), vec2f(0.125, 0.375));

struct Ray {
  start: vec3f,
  dir: vec3f,
}

// Its start is the eye, or level with the eye where rays are parallel, so that distances match those of `fog_ray`.
fn ray_through(uv: vec2f) -> Ray {
  let ndc = vec2f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
  let near = froxels.inv_proj * vec4f(ndc, 1.0, 1.0);
  let mid = froxels.inv_proj * vec4f(ndc, 0.5, 1.0);
  let near_at = near.xyz / near.w;
  let dir = normalize((froxels.world_from_view * vec4f(mid.xyz / mid.w - near_at, 0.0)).xyz);
  var start = view.camera.xyz;
  if (any(view.fog.parallel != vec3f(0.0))) { start += (froxels.world_from_view * vec4f(near_at.xy, 0.0, 0.0)).xyz; }
  return Ray(start, dir);
}

// The lights and the fog volumes whose range the tile's column passes through, a bit for each.
var<private> reaching: array<u32, 8>;
var<private> crossed: array<u32, 2>;

fn passes_near(axis: Ray, corner: Ray, at: vec3f, reach: f32) -> bool {
  let along = clamp(dot(at - axis.start, axis.dir), 0.0, view.fog.volume_range);
  let center = axis.start + axis.dir * along;
  let half_width = distance(center, corner.start + corner.dir * along);
  return distance(at, center) <= reach + half_width;
}

fn find_reaching(axis: Ray, corner: Ray) {
  for (var i = 0u; i < min(scene_lights.count, 256u); i += 1u) {
    let gl = scene_lights.lights[i];
    if (light_kind(gl) == light_directional || passes_near(axis, corner, gl.pos_range.xyz, gl.pos_range.w)) {
      reaching[i / 32u] |= 1u << (i % 32u);
    }
  }
  for (var i = 0u; i < froxels.volume_count; i += 1u) {
    let v = fog_volumes[i];
    let at = -(v.axis_x.xyz * v.axis_x.w + v.axis_y.xyz * v.axis_y.w + v.axis_z.xyz * v.axis_z.w);
    if (v.unbound != 0u || passes_near(axis, corner, at, v.reach)) { crossed[i / 32u] |= 1u << (i % 32u); }
  }
}

// The light that fog between `near` and `far` meters along a ray scatters to the eye, for each part of it the fog takes.
fn scattered(ray: Ray, near: f32, far: f32) -> vec3f {
  let world = ray.start + ray.dir * mix(near, far, 0.5);
  let g = view.fog.anisotropy;
  let sun = hard_sun_shadow(view, shadow_map, shadow_pages, shadow_sampler, world, vec3f(0.0));
  var sum = view.sun_color.rgb * (sun * fog_phase(dot(ray.dir, normalize(view.sun_direction.xyz)), g));
  for (var word = 0u; word < 8u; word += 1u) {
    var bits = reaching[word];
    while (bits != 0u) {
      let gl = scene_lights.lights[word * 32u + firstTrailingBit(bits)];
      bits &= bits - 1u;
      let l = arriving(gl, world);
      if (all(l.color <= vec3f(0.0))) { continue; }
      let kind = light_kind(gl);
      var strength = fog_phase(dot(ray.dir, l.toward), g);
      if (kind != light_directional) {
        strength *= local_shadow(gl, kind, world, vec3f(0.0), l.toward, l.distance);
        // The falloff averaged over the way from near to far: beside the lamp it is far from the falloff at the middle.
        let to_light = gl.pos_range.xyz - ray.start;
        let along = dot(to_light, ray.dir);
        let off = sqrt(max(dot(to_light, to_light) - along * along, 0.0) + 0.01);
        let falloff = (atan((far - along) / off) - atan((near - along) / off)) / (off * (far - near));
        strength *= falloff * (l.distance * l.distance + 0.01);
      }
      sum += l.color * strength;
    }
  }
  return sum;
}

// What the fog volumes add around a point: the color of their fog times its density, and the densities added and cleared.
struct LocalFog {
  color: vec3f,
  added: f32,
  cleared: f32,
}

fn local_fog(world: vec3f) -> LocalFog {
  var sum: LocalFog;
  for (var word = 0u; word < 2u; word += 1u) {
    var bits = crossed[word];
    while (bits != 0u) {
      let v = fog_volumes[word * 32u + firstTrailingBit(bits)];
      bits &= bits - 1u;
      let density = fog_volume_density(v, world);
      sum.color += v.color * max(density, 0.0);
      sum.added += max(density, 0.0);
      sum.cleared += max(-density, 0.0);
    }
  }
  return sum;
}

@compute @workgroup_size(8, 8) fn cs(@builtin(global_invocation_id) id: vec3u) {
  let size = textureDimensions(volume);
  if (any(id.xy >= size)) { return; }
  let center = (vec2f(id.xy) + 0.5) / vec2f(size);
  let axis = ray_through(center);
  find_reaching(axis, ray_through(vec2f(id.xy) / vec2f(size)));
  var rays: array<Ray, samples>;
  for (var i = 0u; i < samples; i += 1u) { rays[i] = ray_through(center + spots[i] / vec2f(size)); }

  let ambient = 0.5 * (view.sky.rgb + view.ground.rgb);
  var light = vec3f(0.0);
  var hidden = 0.0;
  var near = 0.0;
  for (var slice = 0u; slice < u32(fog_slices); slice += 1u) {
    let end = f32(slice + 1u) / fog_slices;
    let far = view.fog.volume_range * end * end;
    let step = (far - near) / f32(samples);
    var arriving_light = vec3f(0.0);
    var local_light = vec3f(0.0);
    var added = 0.0;
    var cleared = 0.0;
    for (var i = 0u; i < samples; i += 1u) {
      let begin = near + step * f32(i);
      let here = scattered(rays[i], begin, begin + step);
      arriving_light += here / f32(samples);
      let fog = local_fog(rays[i].start + rays[i].dir * (begin + 0.5 * step));
      local_light += fog.color * (here + ambient) * step;
      added += fog.added * step;
      cleared += fog.cleared * step;
    }
    var everywhere = 0.0;
    if (view.fog.mode == fog_height) {
      everywhere = fog_height_depth(view.fog, axis.start.y + axis.dir.y * near, axis.dir.y, far - near);
    }
    let light_of_all = (view.fog.color + arriving_light * view.fog.scattering) * everywhere + local_light;
    let part = (1.0 - hidden) * (1.0 - exp(-max(everywhere + added - cleared, 0.0)));
    light += light_of_all / max(everywhere + added, 1e-9) * part;
    hidden += part;
    textureStore(volume, id.xy, slice, vec4f(light, hidden));
    near = far;
  }
}
""",
        });

    private sealed class Resources(CachedPipeline<IGpuComputePipeline> pipeline, IGpuSampler shadow) : IDisposable
    {
        public CachedPipeline<IGpuComputePipeline> Pipeline { get; } = pipeline;
        public IGpuSampler Shadow { get; } = shadow;

        public void Dispose() => Shadow.Dispose();
    }

    private static readonly SharedKey<IGpuTexture> NoneKey = new(static session => session.CreateTexture(new GpuTextureDescriptor
    {
        Label = "icicle.fogVolume.none",
        Format = GpuTextureFormat.Rgba16Float,
        Size = new GpuExtent3D(1, 1, 1),
        Usage = GpuTextureUsage.TextureBinding,
    }));

    private static readonly SharedKey<Resources> ResourcesKey = new(static session =>
    {
        var libraries = new ShaderLibraries();
        libraries.Add(BuiltInShadingModels.IcicleLibrary);
        libraries.Add(ViewUniform.Library);
        libraries.Add(Library);
        return new Resources(
            session.Pipelines.Compute(
                $"{FeatureId}/{session.Tier}",
                new ComputePipelineRequest(
                    () => libraries.Link("icicle_volumetric_fog", session.Tier, session.Device.Features, new Dictionary<string, bool>(StringComparer.Ordinal) { [SunPages.Condition] = true }),
                    new ComputePipelineState { Label = FeatureId, Compute = new ComputeStageState { EntryPoint = "cs" } })),
            SunShadow.CreateShadowSampler(session));
    });

    private static readonly GpuTextureViewDescriptor AsArray = new() { Dimension = GpuTextureViewDimension.D2Array };

    /// <summary>The <c>texture_2d_array</c> the shaders of this View look froxels up in; an empty one when it has none.</summary>
    public static PassBinding Froxels(IGraphBuilder graph, GpuSession session)
    {
        var froxels = graph.TryPublished<GraphTexture>(PublishedResources.FogVolume)
            ?? graph.ImportTexture("icicle.fogVolume.none", session.Shared(NoneKey));
        return new PassBinding(GraphAccess.Read(froxels, GraphTextureUsage.Sampled)) { View = AsArray };
    }

    /// <summary>
    /// How many meters the froxels of a View reach; 0 when it has none, also while their shader still compiles:
    /// the height fog alone then fills in.
    /// </summary>
    public static float RangeOf(GpuSession session, CameraView view, IFrameInputs frame, PostProcessSettings? post, ViewMode mode) =>
        post is { VolumetricFog: true } &&
        (post.FogMode == FogMode.Height || frame.FogVolumes.Length > 0) &&
        mode is ViewMode.Lit or ViewMode.Lighting or ViewMode.LitWireframe or ViewMode.GiProbes &&
        view.Path.Features.Contains(FeatureId) &&
        session.Shared(ResourcesKey).Pipeline.Pipeline is not null
            ? post.VolumetricFogDistance
            : 0f;

    public static IViewFeature Create(GpuSession session, IFrameInputs frame, Func<string, ViewMode> modeOf) =>
        new DelegateViewFeature(
            FeatureId,
            after: ["icicle.shadow", "icicle.visShadow", "icicle.opaque", "icicle.visResolve"],
            before: ["icicle.sky", "icicle.transparent", "icicle.visTransparent", "icicle.particles.render", "icicle.upscale", "icicle.tonemap"],
            publishes: [PublishedResources.FogVolume],
            setup: (graph, context) =>
            {
                var postDisabled = context.Options.TryGetValue("postProcess", out var pp) && pp is false;
                var view = CameraView.FromContext(context);
                if (RangeOf(session, view, frame, postDisabled ? null : frame.PostProcess, modeOf(view.Id)) == 0f) return;

                var (width, height) = OpaqueGeometry.OpaqueGeometry.ViewSizeOf(view);
                if (width == 0u || height == 0u) return;
                var tile = Math.Max(TilePixels, (Math.Max(width, height) + MostTiles - 1u) / MostTiles);
                var (columns, rows) = ((width + tile - 1u) / tile, (height + tile - 1u) / tile);

                var volumes = frame.FogVolumes;
                Span<float> data = stackalloc float[36];
                data.Clear();
                ViewMath.FromAffine(view.Transform).CopyTo(data);
                ViewMath.Invert(view.Projection).CopyTo(data[16..]);
                data[32] = BitConverter.Int32BitsToSingle(volumes.Length / FogVolumes.RecordBytes);

                var volume = graph.CreateTexture(PublishedResources.FogVolume, new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.Rgba16Float,
                    Size = [columns, rows, FogUniform.Slices],
                });
                var resources = session.Shared(ResourcesKey);
                ComputePass.Add(graph, new ComputePassSpec
                {
                    Name = "volumetricFog",
                    Stages = [new ComputeStage(resources.Pipeline, new Workgroups((columns + 7u) / 8u, (rows + 7u) / 8u))],
                    Bindings = new Dictionary<uint, PassBinding>
                    {
                        [0] = GraphAccess.Read(graph.Published<GraphBuffer>(PublishedResources.View), GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(graph.UploadBuffer<float>("icicle.volumetricFog.froxels", data), GraphBufferUsage.Uniform),
                        [2] = new PassBinding(GraphAccess.Read(graph.Published<GraphTexture>(PublishedResources.ShadowMap), GraphTextureUsage.Sampled)) { View = AsArray },
                        [3] = PassBinding.Of(resources.Shadow),
                        [4] = GraphAccess.Read(graph.Published<GraphBuffer>(PublishedResources.Lights), GraphBufferUsage.Storage),
                        [5] = GraphAccess.Read(graph.Published<GraphBuffer>(PublishedResources.LocalShadows), GraphBufferUsage.Uniform),
                        [6] = GraphAccess.Write(volume, GraphTextureUsage.Storage),
                        [7] = GraphAccess.Read(
                            graph.UploadBuffer("icicle.volumetricFog.volumes", volumes.Length > 0 ? volumes : new byte[FogVolumes.RecordBytes]),
                            GraphBufferUsage.Storage),
                        [8] = GraphAccess.Read(SunShadow.PagesOf(graph, session), GraphTextureUsage.Sampled),
                    },
                });
                graph.Publish(PublishedResources.FogVolume, volume);
            });
}
