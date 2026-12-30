using Icicle.Gpu;

namespace Icicle.Render.Gi;

/// <summary>Cached <c>@group(3)</c> DDGI + Global SDF + local Reflection Probe bind group layout, linear sampler, and 1x1 dummy bind group.</summary>
public sealed record DdgiBindResources(
    IGpuBindGroupLayout Layout,
    IGpuSampler Sampler,
    IGpuBindGroup DummyGroup) : IDisposable
{
    private int _disposed;
    internal IGpuBuffer DummyDdgiUniforms { get; init; } = null!;
    internal IGpuBuffer DummyDdgiProbes { get; init; } = null!;
    internal IGpuBuffer DummySdfUniforms { get; init; } = null!;
    internal IGpuBuffer DummyReflectionProbes { get; init; } = null!;
    internal IGpuTexture DummyIrradTex { get; init; } = null!;
    internal IGpuTexture DummyDistTex { get; init; } = null!;
    internal IGpuTexture DummyVolumeTex { get; init; } = null!;
    internal IGpuTextureView DummyIrradView { get; init; } = null!;
    internal IGpuTextureView DummyDistView { get; init; } = null!;
    internal IGpuTextureView DummyVolumeView { get; init; } = null!;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        DummyGroup.Dispose();
        DummyIrradView.Dispose();
        DummyDistView.Dispose();
        DummyVolumeView.Dispose();
        Sampler.Dispose();
        Layout.Dispose();
        foreach (var buf in (IGpuBuffer[])[DummyDdgiUniforms, DummyDdgiProbes, DummySdfUniforms, DummyReflectionProbes])
        {
            buf.Destroy();
            buf.Dispose();
        }
        foreach (var tex in (IGpuTexture[])[DummyIrradTex, DummyDistTex, DummyVolumeTex])
        {
            tex.Destroy();
            tex.Dispose();
        }
    }
}

/// <summary>Resolved graph reads and bind group factory for <c>@group(3)</c>.</summary>
public readonly record struct DdgiGraphBind(
    IReadOnlyList<GraphAccess> Reads,
    Func<IPassResources, IGpuBindGroup> BindGroup);

/// <summary>Shared <c>@group(3)</c> DDGI, Global SDF, and local Reflection Probe contract and WESL modules.</summary>
public static class DdgiBinding
{
    public const int UniformBytes = 304;
    public const int IrradianceTile = 8;
    public const int DistanceTile = 16;
    public const int MaxReflectionProbes = 16;
    public const int ReflectionProbeStrideBytes = 96;
    public const int ReflectionProbeUniformBytes = 16 + MaxReflectionProbes * ReflectionProbeStrideBytes;

    private static readonly SharedKey<DdgiBindResources> ResourcesKey = new(CreateResources);

    /// <summary>Returns the session's shared <c>@group(3)</c> layout, sampler, and 1x1 dummy bind group (<c>cascade_count = 0</c>).</summary>
    public static DdgiBindResources GetResources(GpuSession session) => session.Shared(ResourcesKey);

    /// <summary>Resolves published DDGI/Global SDF and local Reflection Probe graph handles, falling back to dummies for inactive subsystems.</summary>
    public static DdgiGraphBind GraphBinding(
        IGraphBuilder graph,
        IGpuDevice device,
        DdgiBindResources giRes,
        string label)
    {
        var uniforms = graph.TryPublished<GraphBuffer>(PublishedResources.DdgiUniforms);
        var irrad = graph.TryPublished<GraphTexture>(PublishedResources.DdgiIrradiance);
        var dist = graph.TryPublished<GraphTexture>(PublishedResources.DdgiDistance);
        var probes = graph.TryPublished<GraphBuffer>(PublishedResources.DdgiProbes);
        var sdfUniforms = graph.TryPublished<GraphBuffer>(PublishedResources.GlobalSdfUniforms);
        var sdf = graph.TryPublished<GraphTexture>(PublishedResources.GlobalSdf);
        var surface = graph.TryPublished<GraphTexture>(PublishedResources.GlobalSurface);
        var hasDdgi = uniforms is not null && irrad is not null && dist is not null && probes is not null &&
                      sdfUniforms is not null && sdf is not null && surface is not null;
        var reflProbes = graph.TryPublished<GraphBuffer>(PublishedResources.ReflectionProbes);
        if (!hasDdgi && reflProbes is null)
        {
            return new DdgiGraphBind([], _ => giRes.DummyGroup);
        }

        var reads = new List<GraphAccess>(hasDdgi ? 8 : 1);
        if (hasDdgi)
        {
            reads.Add(GraphAccess.Read(uniforms!.Value, GraphBufferUsage.Uniform));
            reads.Add(GraphAccess.Read(irrad!.Value, GraphTextureUsage.Sampled));
            reads.Add(GraphAccess.Read(dist!.Value, GraphTextureUsage.Sampled));
            reads.Add(GraphAccess.Read(probes!.Value, GraphBufferUsage.Storage));
            reads.Add(GraphAccess.Read(sdfUniforms!.Value, GraphBufferUsage.Uniform));
            reads.Add(GraphAccess.Read(sdf!.Value, GraphTextureUsage.Sampled));
            reads.Add(GraphAccess.Read(surface!.Value, GraphTextureUsage.Sampled));
        }
        if (reflProbes is { } rp)
        {
            reads.Add(GraphAccess.Read(rp, GraphBufferUsage.Uniform));
        }

        var arrayView = new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array };
        return new DdgiGraphBind(
            reads,
            r => r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
            {
                Label = label,
                Layout = giRes.Layout,
                Entries =
                [
                    GpuBindGroupEntry.FromBuffer(0, hasDdgi ? r.Buffer(uniforms!.Value) : giRes.DummyDdgiUniforms),
                    GpuBindGroupEntry.FromTextureView(1, hasDdgi ? r.TrackTransient(r.Texture(irrad!.Value).CreateView(arrayView)) : giRes.DummyIrradView),
                    GpuBindGroupEntry.FromTextureView(2, hasDdgi ? r.TrackTransient(r.Texture(dist!.Value).CreateView(arrayView)) : giRes.DummyDistView),
                    GpuBindGroupEntry.FromSampler(3, giRes.Sampler),
                    GpuBindGroupEntry.FromBuffer(4, hasDdgi ? r.Buffer(probes!.Value) : giRes.DummyDdgiProbes),
                    GpuBindGroupEntry.FromBuffer(5, hasDdgi ? r.Buffer(sdfUniforms!.Value) : giRes.DummySdfUniforms),
                    GpuBindGroupEntry.FromTextureView(6, hasDdgi ? r.TrackTransient(r.Texture(sdf!.Value).CreateView()) : giRes.DummyVolumeView),
                    GpuBindGroupEntry.FromTextureView(7, hasDdgi ? r.TrackTransient(r.Texture(surface!.Value).CreateView()) : giRes.DummyVolumeView),
                    GpuBindGroupEntry.FromBuffer(8, reflProbes is { } rpBuf ? r.Buffer(rpBuf) : giRes.DummyReflectionProbes),
                ],
            })));
    }

    /// <summary>Deterministic per-frame 3x3 ray rotation matrix (row-major 9 floats) keyed by <paramref name="frameIndex"/>.</summary>
    public static float[] DeterministicRayRotation(int frameIndex)
    {
        var k = Math.Max(0, frameIndex);
        if (k == 0) return [1, 0, 0, 0, 1, 0, 0, 0, 1];
        static double Fract(double v) => v - Math.Floor(v);
        var u1 = Fract(k * 0.8191725133961645);
        var u2 = Fract(k * 0.6710436067037893);
        var u3 = Fract(k * 0.5497004779019703);
        var a = Math.Sqrt(Math.Max(0, 1 - u1));
        var b = Math.Sqrt(Math.Max(0, u1));
        var t2 = 2 * Math.PI * u2;
        var t3 = 2 * Math.PI * u3;
        var qx = a * Math.Sin(t2);
        var qy = a * Math.Cos(t2);
        var qz = b * Math.Sin(t3);
        var qw = b * Math.Cos(t3);
        var xx = qx * qx;
        var yy = qy * qy;
        var zz = qz * qz;
        var xy = qx * qy;
        var xz = qx * qz;
        var yz = qy * qz;
        var wx = qw * qx;
        var wy = qw * qy;
        var wz = qw * qz;
        return
        [
            (float)(1 - 2 * (yy + zz)), (float)(2 * (xy - wz)), (float)(2 * (xz + wy)),
            (float)(2 * (xy + wz)), (float)(1 - 2 * (xx + zz)), (float)(2 * (yz - wx)),
            (float)(2 * (xz - wy)), (float)(2 * (yz + wx)), (float)(1 - 2 * (xx + yy)),
        ];
    }

    private static DdgiBindResources CreateResources(GpuSession session)
    {
        var device = session.Device;
        const GpuShaderStage vis = GpuShaderStage.Fragment | GpuShaderStage.Compute;
        var layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.gi.ddgi",
            Entries =
            [
                new() { Binding = 0, Visibility = vis, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 1, Visibility = vis, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D2Array } },
                new() { Binding = 2, Visibility = vis, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D2Array } },
                new() { Binding = 3, Visibility = vis, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering } },
                new() { Binding = 4, Visibility = vis, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 5, Visibility = vis, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 6, Visibility = vis, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D3 } },
                new() { Binding = 7, Visibility = vis, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D3 } },
                new() { Binding = 8, Visibility = vis, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
            ],
        });
        var sampler = device.CreateSampler(new GpuSamplerDescriptor
        {
            Label = "icicle.gi.ddgiSampler",
            MagFilter = GpuFilterMode.Linear,
            MinFilter = GpuFilterMode.Linear,
            AddressModeU = GpuAddressMode.ClampToEdge,
            AddressModeV = GpuAddressMode.ClampToEdge,
        });
        var uniformBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.gi.dummyUniforms",
            Size = UniformBytes,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        var probeBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.gi.dummyProbes",
            Size = 16,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
        });
        var dummyIrrad = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.gi.dummyIrradiance",
            Format = GpuTextureFormat.Rgba16Float,
            Size = new GpuExtent3D(1, 1, 1),
            Usage = GpuTextureUsage.TextureBinding,
        });
        var dummyDist = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.gi.dummyDistance",
            Format = GpuTextureFormat.Rgba16Float,
            Size = new GpuExtent3D(1, 1, 1),
            Usage = GpuTextureUsage.TextureBinding,
        });
        var sdfUniformBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.gi.dummySdfUniforms",
            Size = 96,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        var dummyVolume = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.gi.dummyVolume",
            Dimension = GpuTextureDimension.D3,
            Format = GpuTextureFormat.Rgba16Float,
            Size = new GpuExtent3D(1, 1, 1),
            Usage = GpuTextureUsage.TextureBinding,
        });
        var reflProbeBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.gi.dummyReflectionProbes",
            Size = ReflectionProbeUniformBytes,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        var arrayView = new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array };
        var dummyIrradView = dummyIrrad.CreateView(arrayView);
        var dummyDistView = dummyDist.CreateView(arrayView);
        var dummyVolumeView = dummyVolume.CreateView();
        var dummyGroup = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "icicle.gi.dummyGroup",
            Layout = layout,
            Entries =
            [
                GpuBindGroupEntry.FromBuffer(0, uniformBuf),
                GpuBindGroupEntry.FromTextureView(1, dummyIrradView),
                GpuBindGroupEntry.FromTextureView(2, dummyDistView),
                GpuBindGroupEntry.FromSampler(3, sampler),
                GpuBindGroupEntry.FromBuffer(4, probeBuf),
                GpuBindGroupEntry.FromBuffer(5, sdfUniformBuf),
                GpuBindGroupEntry.FromTextureView(6, dummyVolumeView),
                GpuBindGroupEntry.FromTextureView(7, dummyVolumeView),
                GpuBindGroupEntry.FromBuffer(8, reflProbeBuf),
            ],
        });
        var res = new DdgiBindResources(layout, sampler, dummyGroup)
        {
            DummyDdgiUniforms = uniformBuf,
            DummyDdgiProbes = probeBuf,
            DummySdfUniforms = sdfUniformBuf,
            DummyReflectionProbes = reflProbeBuf,
            DummyIrradTex = dummyIrrad,
            DummyDistTex = dummyDist,
            DummyVolumeTex = dummyVolume,
            DummyIrradView = dummyIrradView,
            DummyDistView = dummyDistView,
            DummyVolumeView = dummyVolumeView,
        };
        return res;
    }

    public const string GlobalSdfWesl = """
struct GlobalSdfUniforms {
  info: vec4u,
  cascades: array<vec4f, 4>,
  min_radii: vec4f,
}

struct SdfHit {
  hit: bool,
  backface: bool,
  t: f32,
  position: vec3f,
  cascade: u32,
}

struct GlobalSurfaceSample {
  albedo: vec3f,
  roughness: f32,
  emissive: vec3f,
}

fn global_sdf_uvw(cfg: GlobalSdfUniforms, cascade: u32, world_pos: vec3f) -> vec3f {
  let c = cfg.cascades[cascade];
  let n = f32(cfg.info.y);
  let count = f32(max(cfg.info.x, 1u));
  let half_texel = 0.5 / n;
  let local_u = (world_pos - c.xyz) / (n * c.w) + 0.5;
  let clamped = clamp(local_u, vec3f(half_texel), vec3f(1.0 - half_texel));
  return vec3f((f32(cascade) + clamped.x) / count, clamped.y, clamped.z);
}

fn global_sdf_select_cascade(cfg: GlobalSdfUniforms, world_pos: vec3f, margin_voxels: f32) -> u32 {
  let count = cfg.info.x;
  let half_n = 0.5 * f32(cfg.info.y);
  for (var i = 0u; i < count; i++) {
    let c = cfg.cascades[i];
    let limit = max((half_n - margin_voxels) * c.w, 0.0);
    let d = abs(world_pos - c.xyz);
    if (d.x <= limit && d.y <= limit && d.z <= limit) {
      return i;
    }
  }
  return count;
}

fn sample_global_sdf_cascade(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  cascade: u32,
  world_pos: vec3f,
) -> f32 {
  let uvw = global_sdf_uvw(cfg, cascade, world_pos);
  return textureSampleLevel(sdf_tex, sdf_sampler, uvw, 0.0).r;
}

fn sample_global_sdf(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  world_pos: vec3f,
) -> f32 {
  let count = cfg.info.x;
  if (count == 0u) { return 1e4; }
  let ci = global_sdf_select_cascade(cfg, world_pos, 1.0);
  if (ci >= count) {
    let last = count - 1u;
    let c = cfg.cascades[last];
    let half_ext = 0.5 * f32(cfg.info.y) * c.w;
    let clamped = clamp(world_pos, c.xyz - half_ext, c.xyz + half_ext);
    return sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, last, clamped) + length(world_pos - clamped);
  }
  let d0 = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci, world_pos);
  if (ci + 1u < count) {
    let c = cfg.cascades[ci];
    let half_ext = 0.5 * f32(cfg.info.y) * c.w;
    let rel = abs(world_pos - c.xyz) / half_ext;
    let edge = max(rel.x, max(rel.y, rel.z));
    if (edge > 0.85) {
      let blend = saturate((edge - 0.85) / 0.15);
      let d1 = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci + 1u, world_pos);
      return mix(d0, d1, blend);
    }
  }
  return d0;
}

fn sample_global_sdf_gradient(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  world_pos: vec3f,
  eps: f32,
) -> vec3f {
  let k0 = vec3f( 1.0, -1.0, -1.0);
  let k1 = vec3f(-1.0, -1.0,  1.0);
  let k2 = vec3f(-1.0,  1.0, -1.0);
  let k3 = vec3f( 1.0,  1.0,  1.0);
  let g =
    k0 * sample_global_sdf(sdf_tex, sdf_sampler, cfg, world_pos + k0 * eps) +
    k1 * sample_global_sdf(sdf_tex, sdf_sampler, cfg, world_pos + k1 * eps) +
    k2 * sample_global_sdf(sdf_tex, sdf_sampler, cfg, world_pos + k2 * eps) +
    k3 * sample_global_sdf(sdf_tex, sdf_sampler, cfg, world_pos + k3 * eps);
  let len = length(g);
  return select(vec3f(0.0, 1.0, 0.0), g / len, len > 1e-6);
}

fn sample_global_surface(
  surface_tex: texture_3d<f32>,
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  world_pos: vec3f,
) -> GlobalSurfaceSample {
  let count = cfg.info.x;
  if (count == 0u) { return GlobalSurfaceSample(vec3f(0.0), 1.0, vec3f(0.0)); }
  let ci = min(global_sdf_select_cascade(cfg, world_pos, 0.5), count - 1u);
  let uvw = global_sdf_uvw(cfg, ci, world_pos);
  let surf = textureSampleLevel(surface_tex, sdf_sampler, uvw, 0.0);
  let sdf = textureSampleLevel(sdf_tex, sdf_sampler, uvw, 0.0);
  return GlobalSurfaceSample(surf.rgb * surf.rgb, surf.a, max(sdf.gba, vec3f(0.0)));
}

fn trace_global_sdf(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  origin: vec3f,
  dir: vec3f,
  t_min: f32,
  t_max: f32,
  max_steps: u32,
) -> SdfHit {
  let count = cfg.info.x;
  if (count == 0u) {
    return SdfHit(false, false, t_max, origin + dir * t_max, 0u);
  }
  var t = t_min;
  let start_p = origin + dir * t;
  let start_ci = global_sdf_select_cascade(cfg, start_p, 0.5);
  if (start_ci < count) {
    let d0 = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, start_ci, start_p);
    if (d0 < -0.05 * cfg.cascades[start_ci].w) {
      return SdfHit(true, true, t, start_p, start_ci);
    }
  }
  for (var step = 0u; step < max_steps; step++) {
    if (t >= t_max) { break; }
    let p = origin + dir * t;
    let ci = global_sdf_select_cascade(cfg, p, 0.5);
    if (ci >= count) { break; }
    let voxel = cfg.cascades[ci].w;
    let d = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci, p);
    let min_thick = 0.25 * voxel * saturate(t / voxel);
    if (d < min_thick) {
      let hit_t = max(t + d - min_thick, t_min);
      return SdfHit(true, false, hit_t, origin + dir * hit_t, ci);
    }
    t += max(d, 0.25 * voxel);
  }
  return SdfHit(false, false, t_max, origin + dir * t_max, count - 1u);
}

fn trace_global_sdf_shadow(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  origin: vec3f,
  light_dir: vec3f,
  t_max: f32,
  max_steps: u32,
) -> f32 {
  let count = cfg.info.x;
  if (count == 0u) { return 1.0; }
  var vis = 1.0;
  var t = 0.0;
  let first_ci = global_sdf_select_cascade(cfg, origin, 0.5);
  if (first_ci >= count) { return 1.0; }
  t = 1.25 * cfg.cascades[first_ci].w;
  for (var step = 0u; step < max_steps; step++) {
    if (t >= t_max) { break; }
    let p = origin + light_dir * t;
    let ci = global_sdf_select_cascade(cfg, p, 0.5);
    if (ci >= count) { break; }
    let voxel = cfg.cascades[ci].w;
    let d = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci, p);
    if (d <= 0.1 * voxel) { return 0.0; }
    vis = min(vis, saturate(32.0 * d / max(t, 1e-4)));
    t += max(d, 0.5 * voxel);
  }
  return vis;
}

struct NearField {
  blocked: f32,
  albedo: vec3f,
}

const near_cones = array<vec4f, 6>(
  vec4f(0.0, 0.0, 1.0, 0.25),
  vec4f(0.866025, 0.0, 0.5, 0.15),
  vec4f(0.267617, 0.823639, 0.5, 0.15),
  vec4f(-0.700629, 0.509037, 0.5, 0.15),
  vec4f(-0.700629, -0.509037, 0.5, 0.15),
  vec4f(0.267617, -0.823639, 0.5, 0.15),
);

fn near_field(
  sdf_tex: texture_3d<f32>,
  surface_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  p: vec3f,
  n: vec3f,
  reach: f32,
) -> NearField {
  var out = NearField(0.0, vec3f(0.0));
  let ci = global_sdf_select_cascade(cfg, p, 2.0);
  if (ci >= cfg.info.x) { return out; }
  let voxel = cfg.cascades[ci].w;
  let s = select(-1.0, 1.0, n.z >= 0.0);
  let a = -1.0 / (s + n.z);
  let b = n.x * n.y * a;
  let tx = vec3f(1.0 + s * n.x * n.x * a, s * b, -s * n.x);
  let ty = vec3f(b, s + n.y * n.y * a, -n.y);
  let origin = p + n * (0.5 * voxel);
  let stride = pow(reach / (0.5 * voxel), 1.0 / 6.0);
  for (var i = 0u; i < 6u; i++) {
    let c = near_cones[i];
    let dir = tx * c.x + ty * c.y + n * c.z;
    var vis = 1.0;
    var at = origin;
    var t = 0.5 * voxel;
    for (var k = 0u; k < 6u; k++) {
      let q = origin + dir * t;
      let d = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci, q);
      let v = mix(0.1 + 0.9 * saturate(d / (0.45 * t)), 1.0, smoothstep(0.1, 1.0, t / reach));
      if (v < vis) {
        vis = v;
        at = q;
      }
      t *= stride;
    }
    let blocked = (1.0 - vis) * c.w;
    if (blocked <= 0.0) { continue; }
    let surf = sample_global_surface(surface_tex, sdf_tex, sdf_sampler, cfg, at);
    out.blocked += blocked;
    out.albedo += min(surf.albedo, vec3f(0.9)) * blocked;
  }
  return out;
}
""";

    /// <summary>Shared octahedral unit-vector encoder to <c>[-1, 1]^2</c> used by DDGI, IBL, reflection probes, and HDRI sky.</summary>
    public const string OctEncodeWesl = """
fn oct_encode(n: vec3f) -> vec2f {
  let l1 = abs(n.x) + abs(n.y) + abs(n.z);
  var p = n.xy / max(l1, 1e-6);
  if (n.z < 0.0) {
    p = (1.0 - abs(p.yx)) * select(vec2f(-1.0), vec2f(1.0), p >= vec2f(0.0));
  }
  return p;
}
""";

    private const string DdgiBaseHelpersWesl = OctEncodeWesl + """
struct DdgiUniforms {
  info: vec4u,
  grid_dims: vec4u,
  cascade_origins: array<vec4f, 4>,
  prev_origins: array<vec4f, 4>,
  params: vec4f,
  tuning: vec4f,
  ray_rot0: vec4f,
  ray_rot1: vec4f,
  ray_rot2: vec4f,
  sun_direction: vec4f,
  sun_color: vec4f,
  sky: vec4f,
  ground: vec4f,
}

fn ddgi_sign_not_zero(v: vec2f) -> vec2f {
  return select(vec2f(-1.0), vec2f(1.0), v >= vec2f(0.0));
}

fn ddgi_oct_decode(e: vec2f) -> vec3f {
  var v = vec3f(e.xy, 1.0 - abs(e.x) - abs(e.y));
  if (v.z < 0.0) {
    let folded = (1.0 - abs(v.yx)) * ddgi_sign_not_zero(v.xy);
    v.x = folded.x;
    v.y = folded.y;
  }
  return normalize(v);
}

fn ddgi_oct_border_source(t: vec2u, tile_size: u32) -> vec2u {
  let max_i = tile_size - 1u;
  let inner_max = tile_size - 2u;
  let on_x = t.x == 0u || t.x == max_i;
  let on_y = t.y == 0u || t.y == max_i;
  if (on_x && on_y) {
    return vec2u(select(1u, inner_max, t.x == 0u), select(1u, inner_max, t.y == 0u));
  }
  if (on_y) {
    return vec2u(max_i - t.x, select(inner_max, 1u, t.y == 0u));
  }
  return vec2u(select(inner_max, 1u, t.x == 0u), max_i - t.y);
}

// The remainder of a negative integer is undefined on Vulkan, so only -1 - x is ever divided for those.
fn ddgi_toroidal_slot(grid_coord: vec3i, dims: vec3i) -> vec3i {
  let below = grid_coord < vec3i(0);
  let rest = select(grid_coord, vec3i(-1) - grid_coord, below) % dims;
  return select(rest, dims - vec3i(1) - rest, below);
}

fn ddgi_slot_to_grid(slot: vec3i, min_grid: vec3i, dims: vec3i) -> vec3i {
  return min_grid + ddgi_toroidal_slot(slot - min_grid, dims);
}

fn ddgi_atlas_uv(
  col: u32,
  row: u32,
  cols: u32,
  rows: u32,
  tile_size: u32,
  dir: vec3f,
) -> vec2f {
  let inner = f32(tile_size - 2u);
  let oct = oct_encode(normalize(dir)) * 0.5 + 0.5;
  let px = vec2f(f32(col * tile_size), f32(row * tile_size)) + vec2f(1.0) + oct * inner;
  return px / vec2f(f32(cols * tile_size), f32(rows * tile_size));
}

fn ddgi_cascade_origin(cfg: DdgiUniforms, cascade: u32, use_prev: bool) -> vec3i {
  let raw = select(cfg.cascade_origins[cascade].xyz, cfg.prev_origins[cascade].xyz, use_prev);
  return vec3i(round(raw));
}

fn ddgi_select_cascade_ex(cfg: DdgiUniforms, world_pos: vec3f, use_prev: bool) -> u32 {
  let count = cfg.info.x;
  let dims = vec3i(cfg.grid_dims.xyz);
  let half_dims = dims / 2;
  for (var c = 0u; c < count; c++) {
    let origin_i = ddgi_cascade_origin(cfg, c, use_prev);
    let spacing = cfg.cascade_origins[c].w;
    let min_w = vec3f(origin_i - half_dims) * spacing;
    let max_w = vec3f(origin_i - half_dims + dims - vec3i(1)) * spacing;
    if (all(world_pos >= min_w) && all(world_pos <= max_w)) {
      return c;
    }
  }
  return count;
}

fn ddgi_select_cascade(cfg: DdgiUniforms, world_pos: vec3f) -> u32 {
  return ddgi_select_cascade_ex(cfg, world_pos, false);
}

fn ddgi_probe_is_active(w: f32) -> bool {
  return w < 0.5 || (w > 1.5 && w < 2.5);
}

fn ddgi_sd_round_box(p: vec3f, b: vec3f, r: f32) -> f32 {
  let q = abs(p) - b;
  return length(max(q, vec3f(0.0))) + min(max(q.x, max(q.y, q.z)), 0.0) - r;
}

fn ddgi_cascade_edge_blend(cfg: DdgiUniforms, cascade: u32, world_pos: vec3f) -> f32 {
  let dims = vec3i(cfg.grid_dims.xyz);
  let half_dims = dims / 2;
  let origin_i = vec3i(round(cfg.cascade_origins[cascade].xyz));
  let spacing = cfg.cascade_origins[cascade].w;
  let min_w = vec3f(origin_i - half_dims) * spacing;
  let max_w = vec3f(origin_i - half_dims + dims - vec3i(1)) * spacing;
  let center = 0.5 * (min_w + max_w);
  let half_ext = max(0.5 * (max_w - min_w), vec3f(spacing));
  let margin = min(1.5 * spacing, min(half_ext.x, min(half_ext.y, half_ext.z)) * 0.25);
  let inner_ext = max(half_ext - vec3f(margin), vec3f(0.0));
  let d = ddgi_sd_round_box(world_pos - center, inner_ext, 0.0);
  return saturate(d / max(margin, 1e-4));
}

// How far apart the probes around a point are. It turns into that of the next grid toward the edge of this one: in a surface right on
// the edge, rounding picks one grid or the other from pixel to pixel, and a step would show as a pattern.
fn ddgi_spacing_at(cfg: DdgiUniforms, cascade: u32, edge_blend: f32) -> f32 {
  return mix(cfg.cascade_origins[cascade].w, cfg.cascade_origins[min(cascade + 1u, cfg.info.x - 1u)].w, edge_blend);
}
""";

    public const string DdgiCageWesl = """
struct DdgiCage {
  slots: array<vec2u, 8>,
  weights: array<f32, 8>,
  weight_sum: f32,
}

fn ddgi_cage(
  cfg: DdgiUniforms,
  dist_tex: texture_2d_array<f32>,
  samp: sampler,
  g_sdf_cfg: GlobalSdfUniforms,
  g_sdf_tex: texture_3d<f32>,
  g_sdf_samp: sampler,
  cascade: u32,
  world_pos: vec3f,
  normal: vec3f,
  view_dir: vec3f,
  use_prev: bool,
) -> DdgiCage {
  let dims = vec3i(cfg.grid_dims.xyz);
  let cols = u32(dims.x * dims.z);
  let rows = u32(dims.y);
  let spacing = cfg.cascade_origins[cascade].w;
  let min_grid = ddgi_cascade_origin(cfg, cascade, use_prev) - dims / 2;

  let p_bias = world_pos + (normal * cfg.params.y + view_dir * cfg.params.z) * spacing;
  let max_local = vec3f(dims - vec3i(1)) - vec3f(1e-4);
  let grid_f = clamp(p_bias / spacing - vec3f(min_grid), vec3f(0.0), max_local);
  let base_local = vec3i(floor(grid_f));
  let alpha = grid_f - vec3f(base_local);

  var sdf_ci = g_sdf_cfg.info.x;
  var sdf_voxel = 0.0;
  if (g_sdf_cfg.info.x > 0u) {
    sdf_ci = global_sdf_select_cascade(g_sdf_cfg, p_bias, 0.5);
    if (sdf_ci < g_sdf_cfg.info.x) {
      sdf_voxel = g_sdf_cfg.cascades[sdf_ci].w;
    }
  }

  var cage: DdgiCage;
  for (var k = 0u; k < 8u; k++) {
    let off = vec3i(i32(k & 1u), i32((k >> 1u) & 1u), i32((k >> 2u) & 1u));
    let g_coord = min_grid + base_local + off;
    let slot = ddgi_toroidal_slot(g_coord, dims);
    let col = u32(slot.x + slot.z * dims.x);
    let row = u32(slot.y);
    let p_state = ddgi_probes[cascade * cfg.grid_dims.w + row * cols + col];

    var sample_col = col;
    var sample_row = row;
    var fb_atten = 1.0;
    var probe_pos = vec3f(g_coord) * spacing + p_state.xyz;
    if (!ddgi_probe_is_active(p_state.w)) {
      if (p_state.w >= 2.5) { continue; }
      sample_col = u32(round(p_state.x));
      sample_row = u32(round(p_state.y));
      fb_atten = 1.0 / max(p_state.z, 1.0);
      let fb_slot = vec3i(i32(sample_col % u32(dims.x)), i32(sample_row), i32(sample_col / u32(dims.x)));
      let fb_grid = ddgi_slot_to_grid(fb_slot, min_grid, dims);
      let fb_state = ddgi_probes[cascade * cfg.grid_dims.w + sample_row * cols + sample_col];
      probe_pos = vec3f(fb_grid) * spacing + fb_state.xyz;
    }
    cage.slots[k] = vec2u(sample_col, sample_row);

    let to_unbiased = probe_pos - world_pos;
    let to_biased = probe_pos - p_bias;
    let dist_biased = length(to_biased);
    let dir_unbiased = to_unbiased / max(length(to_unbiased), 1e-5);
    let dir_biased = to_biased / max(dist_biased, 1e-5);

    let wrap = (dot(normal, dir_unbiased) + 1.0) * 0.5;
    var w = (wrap * wrap + 0.2) * fb_atten;

    // Always test Chebyshev visibility against the actual sampled probe's moments, including JFA fallbacks.
    let dist_uv = ddgi_atlas_uv(sample_col, sample_row, cols, rows, 16u, -dir_biased);
    let moments = textureSampleLevel(dist_tex, samp, dist_uv, cascade, 0.0).rg;
    if (dist_biased > moments.x) {
      let variance = abs(moments.y - moments.x * moments.x);
      let diff = dist_biased - moments.x;
      let v = variance / max(variance + diff * diff, 1e-5);
      w *= v * v * v;
    }

    // Reject probes whose segment from p_bias crosses solid geometry in the already-bound Global SDF.
    if (w > 1e-4 && sdf_voxel > 0.0 && dist_biased > sdf_voxel) {
      let min_margin = -0.25 * sdf_voxel;
      var min_sdf = sample_global_sdf(g_sdf_tex, g_sdf_samp, g_sdf_cfg, mix(p_bias, probe_pos, 0.35));
      if (min_sdf > min_margin) {
        min_sdf = min(min_sdf, sample_global_sdf(g_sdf_tex, g_sdf_samp, g_sdf_cfg, mix(p_bias, probe_pos, 0.65)));
      }
      w *= smoothstep(min_margin, 0.0, min_sdf);
    }

    if (w < 0.2) {
      w *= (w * w) / 0.04;
    }

    let trilin = mix(vec3f(1.0) - alpha, alpha, vec3f(off));
    let tri_w = trilin.x * trilin.y * trilin.z + 1e-4;
    cage.weights[k] = w * tri_w;
    cage.weight_sum += cage.weights[k];
  }
  return cage;
}

fn ddgi_cage_irradiance(
  cfg: DdgiUniforms,
  irrad_tex: texture_2d_array<f32>,
  samp: sampler,
  cage: DdgiCage,
  cascade: u32,
  dir: vec3f,
) -> vec3f {
  let cols = cfg.grid_dims.x * cfg.grid_dims.z;
  var sum = vec3f(0.0);
  for (var k = 0u; k < 8u; k++) {
    if (cage.weights[k] <= 0.0) { continue; }
    let uv = ddgi_atlas_uv(cage.slots[k].x, cage.slots[k].y, cols, cfg.grid_dims.y, 8u, dir);
    sum += cage.weights[k] * max(textureSampleLevel(irrad_tex, samp, uv, cascade, 0.0).rgb, vec3f(0.0));
  }
  return sum / max(cage.weight_sum, 1e-6);
}

fn ddgi_sample_cascade_ex(
  cfg: DdgiUniforms,
  irrad_tex: texture_2d_array<f32>,
  dist_tex: texture_2d_array<f32>,
  samp: sampler,
  g_sdf_cfg: GlobalSdfUniforms,
  g_sdf_tex: texture_3d<f32>,
  g_sdf_samp: sampler,
  cascade: u32,
  world_pos: vec3f,
  normal: vec3f,
  view_dir: vec3f,
  sample_dir: vec3f,
  use_prev: bool,
) -> vec4f {
  let cage = ddgi_cage(
    cfg, dist_tex, samp, g_sdf_cfg, g_sdf_tex, g_sdf_samp, cascade, world_pos, normal, view_dir, use_prev,
  );
  if (cage.weight_sum <= 1e-6) { return vec4f(0.0); }
  return vec4f(ddgi_cage_irradiance(cfg, irrad_tex, samp, cage, cascade, sample_dir), 1.0);
}

fn ddgi_sample_cascade(
  cfg: DdgiUniforms,
  irrad_tex: texture_2d_array<f32>,
  dist_tex: texture_2d_array<f32>,
  samp: sampler,
  g_sdf_cfg: GlobalSdfUniforms,
  g_sdf_tex: texture_3d<f32>,
  g_sdf_samp: sampler,
  cascade: u32,
  world_pos: vec3f,
  normal: vec3f,
  view_dir: vec3f,
  sample_dir: vec3f,
) -> vec4f {
  return ddgi_sample_cascade_ex(
    cfg, irrad_tex, dist_tex, samp, g_sdf_cfg, g_sdf_tex, g_sdf_samp,
    cascade, world_pos, normal, view_dir, sample_dir, false,
  );
}
""";

    public const string DdgiCommonWesl = DdgiBaseHelpersWesl + """

@group(constants::ddgi_probes_group) @binding(constants::ddgi_probes_binding)
var<storage, read> ddgi_probes: array<vec4f>;
""";

    public const string GiModuleWesl = """
import icicle_texture::sample_level;
import package::global_sdf::{
  GlobalSdfUniforms,
  global_sdf_select_cascade,
  sample_global_sdf,
  NearField,
  near_field,
};
""" + DdgiBaseHelpersWesl + DdgiCageWesl + """

struct ReflectionProbeData {
  inv_row0: vec4f,
  inv_row1: vec4f,
  inv_row2: vec4f,
  extents_blend: vec4f,
  capture_flags: vec4f,
  sample_params: vec4f,
}

struct ReflectionProbeUniforms {
  info: vec4u,
  probes: array<ReflectionProbeData, 16>,
}

@group(3) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(3) @binding(1) var ddgi_irradiance: texture_2d_array<f32>;
@group(3) @binding(2) var ddgi_distance: texture_2d_array<f32>;
@group(3) @binding(3) var ddgi_sampler: sampler;
@group(3) @binding(4) var<storage, read> ddgi_probes: array<vec4f>;
@group(3) @binding(5) var<uniform> gi_sdf_cfg: GlobalSdfUniforms;
@group(3) @binding(6) var gi_sdf: texture_3d<f32>;
@group(3) @binding(7) var gi_surface: texture_3d<f32>;
@group(3) @binding(8) var<uniform> reflection_probes: ReflectionProbeUniforms;

const ENV_RGBM_MAX = 32.0;

var<private> gi_sky: vec3f;
var<private> gi_ground: vec3f;
var<private> gi_world_pos: vec3f;
var<private> gi_force_hemisphere: bool;
var<private> gi_has_lightmap: bool;
var<private> gi_lightmap_rgb: vec3f;
var<private> gi_lightmap_hybrid: bool;
var<private> gi_lightmap_direct: bool;
var<private> gi_env_handle: u32;
var<private> gi_env_max_mip: f32;
var<private> gi_env_intensity: f32;
var<private> gi_env_rot_cos: f32;
var<private> gi_env_rot_sin: f32;
var<private> gi_probes_enabled: bool;

var<private> gi_cascade: u32;
var<private> gi_cages: array<DdgiCage, 2>;
var<private> gi_blend: f32;
var<private> gi_near: NearField;

fn set_hemisphere(sky_color: vec3f, ground_color: vec3f) {
  gi_sky = sky_color;
  gi_ground = ground_color;
  gi_force_hemisphere = true;
  gi_has_lightmap = false;
  gi_lightmap_hybrid = false;
  gi_lightmap_direct = false;
  gi_env_handle = 0u;
  gi_env_max_mip = 0.0;
  gi_env_intensity = 0.0;
  gi_env_rot_cos = 1.0;
  gi_env_rot_sin = 0.0;
  gi_probes_enabled = false;
}

fn set_env(handle: u32, max_mip: f32, intensity: f32, rot_cos: f32, rot_sin: f32) {
  gi_env_handle = handle;
  gi_env_max_mip = max_mip;
  gi_env_intensity = intensity;
  gi_env_rot_cos = rot_cos;
  gi_env_rot_sin = rot_sin;
  gi_probes_enabled = true;
}

fn has_env() -> bool {
  return gi_env_handle != 0u || (gi_probes_enabled && reflection_probes.info.x > 0u);
}

fn set_lightmap_irradiance(rgb: vec3f, hybrid: bool, baked_direct: bool) {
  gi_lightmap_rgb = max(rgb, vec3f(0.0));
  gi_has_lightmap = true;
  gi_lightmap_hybrid = hybrid;
  gi_lightmap_direct = baked_direct;
}

fn lightmap_has_direct() -> bool {
  return gi_has_lightmap && gi_lightmap_direct;
}

// Looks up the light around a surface, after `set_hemisphere`. Its code is long and drivers write it out again at every call, so a
// shader has one call of it.
fn set_gi_context(world_pos: vec3f, normal: vec3f, view_dir: vec3f) {
  set_volume_gi_context(world_pos, normal, view_dir);
  if (gi_force_hemisphere || gi_cascade >= ddgi.info.x) { return; }
  gi_near = near_field(gi_sdf, gi_surface, ddgi_sampler, gi_sdf_cfg, world_pos, normal, 1.5 * ddgi_spacing_at(ddgi, gi_cascade, gi_blend));
}

// The same for a point in a volume, where nothing right next to it takes light away.
fn set_volume_gi_context(world_pos: vec3f, normal: vec3f, view_dir: vec3f) {
  gi_world_pos = world_pos;
  gi_force_hemisphere = (ddgi.info.x == 0u);
  gi_near = NearField(0.0, vec3f(0.0));
  gi_cages[0].weight_sum = 0.0;
  gi_cages[1].weight_sum = 0.0;
  gi_blend = 1.0;
  if (gi_force_hemisphere) { return; }
  gi_cascade = ddgi_select_cascade(ddgi, world_pos);
  if (gi_cascade >= ddgi.info.x) { return; }
  gi_blend = ddgi_cascade_edge_blend(ddgi, gi_cascade, world_pos);
  for (var i = 0u; i < 2u; i++) {
    // The next cascade counts near the edge of this one, and where this one has no probe that sees the point.
    if (i == 1u && ((gi_blend <= 0.0 && gi_cages[0].weight_sum > 1e-6) || gi_cascade + 1u >= ddgi.info.x)) { break; }
    gi_cages[i] = ddgi_cage(
      ddgi, ddgi_distance, ddgi_sampler, gi_sdf_cfg, gi_sdf, ddgi_sampler,
      gi_cascade + i, world_pos, normal, view_dir, false,
    );
  }
}

fn probe_irradiance(dir: vec3f) -> vec3f {
  let hemi = mix(gi_ground, gi_sky, saturate(dir.y * 0.5 + 0.5));
  let inner_valid = gi_cages[0].weight_sum > 1e-6;
  let blend = select(1.0, gi_blend, inner_valid);
  var sum = vec3f(0.0);
  for (var i = 0u; i < 2u; i++) {
    let share = select(1.0 - blend, blend, i == 1u);
    if (share <= 0.0) { continue; }
    var light = hemi;
    if (gi_cages[i].weight_sum > 1e-6) {
      light = ddgi_cage_irradiance(ddgi, ddgi_irradiance, ddgi_sampler, gi_cages[i], gi_cascade + i, dir) * ddgi.params.w;
    }
    sum += share * light;
  }
  return sum;
}

fn indirect_radiance(dir: vec3f) -> vec3f {
  if (gi_force_hemisphere) { return mix(gi_ground, gi_sky, saturate(dir.y * 0.5 + 0.5)); }
  return probe_irradiance(dir);
}

fn near_field_bounce(far: vec3f) -> vec3f {
  if (gi_force_hemisphere) { return far; }
  return far * (1.0 - gi_near.blocked) / (1.0 - gi_near.albedo);
}

fn dynamic_irradiance(dir: vec3f) -> vec3f {
  return near_field_bounce(indirect_radiance(dir));
}

fn irradiance(dir: vec3f) -> vec3f {
  if (gi_has_lightmap && (!gi_lightmap_hybrid || gi_force_hemisphere)) { return gi_lightmap_rgb; }
  let diffuse = dynamic_irradiance(dir);
  if (gi_has_lightmap) { return mix(diffuse, gi_lightmap_rgb, 0.5); }
  return diffuse;
}

fn rotate_env_dir(dir: vec3f, cos_r: f32, sin_r: f32) -> vec3f {
  return vec3f(
    dir.x * cos_r + dir.z * sin_r,
    dir.y,
    -dir.x * sin_r + dir.z * cos_r,
  );
}

fn sample_env(dir: vec3f, roughness: f32) -> vec3f {
  let rot = rotate_env_dir(normalize(dir), gi_env_rot_cos, gi_env_rot_sin);
  let oct = oct_encode(rot) * 0.5 + 0.5;
  let lod = saturate(roughness) * gi_env_max_mip;
  let rgbm = sample_level(gi_env_handle, oct, lod);
  return rgbm.rgb * (rgbm.a * ENV_RGBM_MAX) * gi_env_intensity;
}

fn sample_reflection_probes(reflect_dir: vec3f, roughness: f32) -> vec4f {
  let count = min(reflection_probes.info.x, 16u);
  if (!gi_probes_enabled || count == 0u) { return vec4f(0.0); }
  let r = normalize(reflect_dir);
  let rough = saturate(roughness);
  var accum = vec3f(0.0);
  var remaining = 1.0;

  for (var i = 0u; i < count; i++) {
    let p = reflection_probes.probes[i];
    let local_pos = vec3f(
      dot(p.inv_row0.xyz, gi_world_pos) + p.inv_row0.w,
      dot(p.inv_row1.xyz, gi_world_pos) + p.inv_row1.w,
      dot(p.inv_row2.xyz, gi_world_pos) + p.inv_row2.w,
    );
    let half_ext = p.extents_blend.xyz;
    let dist_inside = half_ext - abs(local_pos);
    let min_inside = min(dist_inside.x, min(dist_inside.y, dist_inside.z));
    if (min_inside <= 0.0) { continue; }

    let blend = max(p.extents_blend.w, 1e-4);
    let w = smoothstep(0.0, 1.0, saturate(min_inside / blend));
    if (w <= 1e-4) { continue; }

    let handle = bitcast<u32>(p.sample_params.x);
    if (handle == 0u) { continue; }

    var sample_dir = r;
    if (p.capture_flags.w > 0.5) {
      let local_r = vec3f(
        dot(p.inv_row0.xyz, r),
        dot(p.inv_row1.xyz, r),
        dot(p.inv_row2.xyz, r),
      );
      let safe_r = vec3f(
        select(local_r.x, select(-1e-5, 1e-5, local_r.x >= 0.0), abs(local_r.x) < 1e-5),
        select(local_r.y, select(-1e-5, 1e-5, local_r.y >= 0.0), abs(local_r.y) < 1e-5),
        select(local_r.z, select(-1e-5, 1e-5, local_r.z >= 0.0), abs(local_r.z) < 1e-5),
      );
      let inv_r = 1.0 / safe_r;
      let t0 = (-half_ext - local_pos) * inv_r;
      let t1 = (half_ext - local_pos) * inv_r;
      let t_max = max(t0, t1);
      let t_hit = min(t_max.x, min(t_max.y, t_max.z));
      if (t_hit > 1e-5) {
        let world_hit = gi_world_pos + r * t_hit;
        let world_dir = world_hit - p.capture_flags.xyz;
        let len_sq = dot(world_dir, world_dir);
        if (len_sq > 1e-10) {
          sample_dir = world_dir * inverseSqrt(len_sq);
        }
      }
    }

    let oct = oct_encode(sample_dir) * 0.5 + 0.5;
    let lod = rough * p.sample_params.y;
    let rgbm = sample_level(handle, oct, lod);
    let col = rgbm.rgb * (rgbm.a * ENV_RGBM_MAX) * p.sample_params.z;

    let contrib = w * remaining;
    accum += col * contrib;
    remaining *= (1.0 - w);
    if (remaining <= 1e-3) { break; }
  }
  return vec4f(accum, 1.0 - remaining);
}

fn specular_indirect(reflect_dir: vec3f, roughness: f32) -> vec3f {
  let local_probe = sample_reflection_probes(reflect_dir, roughness);
  let remaining = 1.0 - local_probe.a;
  if (remaining <= 1e-3) { return local_probe.rgb; }

  let far = indirect_radiance(reflect_dir);
  let gloss = mix(1.0, 0.85, roughness);
  var fallback = far;
  if (gi_env_handle != 0u) {
    fallback = sample_env(reflect_dir, roughness);
    if (!gi_force_hemisphere) {
      fallback = mix(far * gloss, fallback, 1.0 - gi_near.blocked);
    }
  } else if (!gi_force_hemisphere) {
    fallback = near_field_bounce(far) * gloss;
  }
  return local_probe.rgb + fallback * remaining;
}

var<private> gi_surface_normal: vec3f;
var<private> gi_surface_roughness: f32;
var<private> gi_surface_weight: vec3f;
var<private> gi_surface_reflected: vec3f;
var<private> gi_surface_albedo: vec3f;

// What a surface scatters of the light of its surroundings that falls on it. A shading model adds it through this, once: it tells
// screen-space indirect light how much the surface scatters.
fn scatter(light: vec3f, albedo: vec3f) -> vec3f {
  gi_surface_albedo = albedo;
  return light * albedo;
}

// The light a surface reflects of its surroundings, each channel times `weight`. A shading model adds it through this, once: where
// the picture shows what the surface reflects, screen-space reflections then put that in its place.
fn reflection(n: vec3f, v: vec3f, roughness: f32, weight: vec3f) -> vec3f {
  gi_surface_normal = n;
  gi_surface_roughness = roughness;
  gi_surface_weight = weight;
  gi_surface_reflected = weight * specular_indirect(reflect(-v, n), roughness);
  return gi_surface_reflected;
}

fn pack_shared_exponent(color: vec3f) -> u32 {
  let c = clamp(color, vec3f(0.0), vec3f(65000.0));
  let most = max(max(c.r, max(c.g, c.b)), 1.52587890625e-5);
  var exponent = floor(log2(most)) + 16.0;
  if (round(most / exp2(exponent - 24.0)) > 511.0) { exponent += 1.0; }
  let bits = vec3u(round(c / exp2(exponent - 24.0)));
  return bits.r | (bits.g << 9u) | (bits.b << 18u) | (u32(exponent) << 27u);
}

// What the last `reflection` and `scatter` were of; all zero for a surface without them.
fn packed_surface() -> vec4u {
  return vec4u(
    pack2x16snorm(oct_encode(gi_surface_normal)),
    pack4x8unorm(vec4f(gi_surface_weight, gi_surface_roughness)),
    pack_shared_exponent(gi_surface_reflected),
    pack4x8unorm(vec4f(gi_surface_albedo, 0.0)),
  );
}
""";
}
