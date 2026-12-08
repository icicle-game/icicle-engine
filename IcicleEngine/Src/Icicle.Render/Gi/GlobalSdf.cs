using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

public sealed record GlobalSdfOptions
{
    public required GpuSession Session { get; init; }
    public required InstancePool Instances { get; init; }
    public required MeshSdfPool MeshSdf { get; init; }
    public required MaterialTable Materials { get; init; }
    public required TexturePages Pages { get; init; }
    public required TextureTable Textures { get; init; }
    public int CascadeCount { get; init; } = 1;
    public int Resolution { get; init; } = 32;
    public IReadOnlyList<float>? CascadeRadii { get; init; }
}

public readonly record struct GlobalSdfGraphHandles(
    bool Compiled,
    GraphTexture Sdf,
    GraphTexture Surface,
    GraphBuffer Uniforms,
    GraphTexture Nearest,
    GraphBuffer Instances,
    GraphBuffer MeshSdf);

/// <summary>
/// Multi-cascade 3D Global SDF + co-located Surface Voxel Cache composite pass (<c>gi.global_sdf</c>).
/// Stacks cascades along the X axis into three 3D textures:
/// <c>icicle.globalSdf</c> (<c>rgba16float</c>: distance + HDR emissive),
/// <c>icicle.globalSurface</c> (<c>rgba8unorm</c>: sqrt(albedo) + roughness),
/// and <c>icicle.globalInstances</c> (<c>r32uint</c>: 1 + nearest instance slot).
/// </summary>
public sealed class GlobalSdf : IDisposable
{
    public const int UniformBytes = 96;
    private static readonly float[] DefaultRadii = [8f, 24f, 72f, 216f];

    private const string InjectShader = """
import icicle_instance_pool::Instance;
import icicle_instance_sdf::instance_sdf_scaled;
import icicle_gi_material::GiMaterial;
import icicle_texture::sample;
import icicle_global_sdf_local::GlobalSdfUniforms;

@group(0) @binding(0) var<uniform> cfg: GlobalSdfUniforms;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;
@group(0) @binding(3) var<storage, read> gi_materials: array<GiMaterial>;
@group(0) @binding(4) var global_sdf: texture_storage_3d<rgba16float, write>;
@group(0) @binding(5) var global_surface: texture_storage_3d<rgba8unorm, write>;
@group(0) @binding(6) var global_instances: texture_storage_3d<r32uint, write>;

var<workgroup> brick_bound: array<f32, 64>;
var<workgroup> batch_inst: array<u32, 64>;
var<workgroup> batch_scale: array<vec3f, 64>;
var<workgroup> batch_sphere: array<vec4f, 64>;
var<workgroup> batch_count: atomic<u32>;

@compute @workgroup_size(4, 4, 4) fn inject(
  @builtin(global_invocation_id) id: vec3u,
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_index) lidx: u32,
) {
  let n = cfg.info.y;
  let cascade_count = cfg.info.x;
  let inst_count = cfg.info.z;
  let total_x = n * cascade_count;
  let is_active = id.x < total_x && id.y < n && id.z < n;

  let first_x = wg.x * 4u;
  let last_x = min(first_x + 3u, max(total_x, 1u) - 1u);
  let brick_cascade = min(first_x / n, cascade_count - 1u);
  let same_cascade = first_x < total_x && brick_cascade == (last_x / n);
  let brick_c = cfg.cascades[brick_cascade];
  let brick_voxel_size = brick_c.w;
  let brick_min_radius = cfg.min_radii[brick_cascade];
  let brick_init_d = 0.5 * f32(n) * brick_voxel_size;
  let brick_r = 2.0 * 1.7320508 * brick_voxel_size;
  let brick_vx = first_x - brick_cascade * n;
  let brick_center = brick_c.xyz + (vec3f(f32(brick_vx), f32(wg.y * 4u), f32(wg.z * 4u)) + 2.0 - 0.5 * f32(n)) * brick_voxel_size;

  // Pass 1: cooperative conservative upper bound across the 4x4x4 brick (skip degenerate transforms).
  var local_upper = select(1e30, brick_init_d, same_cascade);
  if (same_cascade) {
    for (var i = lidx; i < inst_count; i += 64u) {
      let inst = instances[i];
      if (inst.cluster_count == 0u || inst.sdf_id == 0u) { continue; }
      if ((bitcast<u32>(gi_materials[inst.material].emissive_flags.w) & 2u) != 0u) { continue; }
      let r0 = inst.world[0].xyz;
      let r1 = inst.world[1].xyz;
      let r2 = inst.world[2].xyz;
      let sx = length(vec3f(r0.x, r1.x, r2.x));
      let sy = length(vec3f(r0.y, r1.y, r2.y));
      let sz = length(vec3f(r0.z, r1.z, r2.z));
      let world_r = inst.bounds.w * max(sx, max(sy, sz));
      if (world_r < brick_min_radius) { continue; }
      if (min(sx, min(sy, sz)) < 1e-5 || abs(dot(r0, cross(r1, r2))) < 1e-8) { continue; }
      let world_center = vec4f(inst.bounds.xyz, 1.0) * inst.world;
      local_upper = min(local_upper, length(brick_center - world_center) + world_r + brick_r);
    }
  }
  brick_bound[lidx] = local_upper;
  workgroupBarrier();

  for (var s = 32u; s > 0u; s >>= 1u) {
    if (lidx < s) {
      brick_bound[lidx] = min(brick_bound[lidx], brick_bound[lidx + s]);
    }
    workgroupBarrier();
  }
  let brick_max_d = brick_bound[0];

  let cascade = select(0u, id.x / n, is_active);
  let vx = select(0u, id.x - cascade * n, is_active);
  let c = cfg.cascades[cascade];
  let voxel_size = c.w;
  let world_p = c.xyz + (vec3f(f32(vx), f32(id.y), f32(id.z)) + 0.5 - 0.5 * f32(n)) * voxel_size;
  let min_radius = cfg.min_radii[cascade];

  var best_d = 0.5 * f32(n) * voxel_size;
  var best_inst = 0xffffffffu;
  var best_uv = vec2f(0.0);

  // Pass 2: tiled 64-instance batches so bricks touching >64 instances never drop candidates.
  for (var base = 0u; base < inst_count; base += 64u) {
    if (lidx == 0u) { atomicStore(&batch_count, 0u); }
    workgroupBarrier();

    let i = base + lidx;
    if (i < inst_count) {
      let inst = instances[i];
      if (inst.cluster_count != 0u && inst.sdf_id != 0u &&
          (bitcast<u32>(gi_materials[inst.material].emissive_flags.w) & 2u) == 0u) {
        let r0 = inst.world[0].xyz;
        let r1 = inst.world[1].xyz;
        let r2 = inst.world[2].xyz;
        let scale = vec3f(
          length(vec3f(r0.x, r1.x, r2.x)),
          length(vec3f(r0.y, r1.y, r2.y)),
          length(vec3f(r0.z, r1.z, r2.z)),
        );
        let world_r = inst.bounds.w * max(scale.x, max(scale.y, scale.z));
        let world_center = vec4f(inst.bounds.xyz, 1.0) * inst.world;
        let keep = !same_cascade ||
          (world_r >= brick_min_radius && length(brick_center - world_center) - world_r - brick_r <= brick_max_d);
        if (keep) {
          let dst = atomicAdd(&batch_count, 1u);
          batch_inst[dst] = i;
          batch_scale[dst] = scale;
          batch_sphere[dst] = vec4f(world_center, world_r);
        }
      }
    }
    workgroupBarrier();

    if (is_active) {
      let count = atomicLoad(&batch_count);
      for (var k = 0u; k < count; k += 1u) {
        let sph = batch_sphere[k];
        if (sph.w < min_radius) { continue; }
        if (length(world_p - sph.xyz) - sph.w > max(best_d, 0.0)) { continue; }
        let idx = batch_inst[k];
        let hit = instance_sdf_scaled(instances[idx], world_p, batch_scale[k]);
        if (!hit.valid) { continue; }
        let world_d = hit.distance;

        var take = false;
        if (best_d < 0.0 && world_d < 0.0) {
          if (world_d > best_d || (world_d == best_d && idx < best_inst)) { take = true; }
        } else if (world_d < best_d || (world_d == best_d && idx < best_inst)) {
          take = true;
        }
        if (take) {
          best_d = world_d;
          best_inst = idx;
          best_uv = hit.uv;
        }
      }
    }
    workgroupBarrier();
  }

  if (!is_active) { return; }

  var albedo = vec3f(0.0);
  var emissive = vec3f(0.0);
  var roughness = 1.0;

  if (best_inst != 0xffffffffu && abs(best_d) <= 4.0 * voxel_size) {
    let mat = gi_materials[instances[best_inst].material];
    let uv_scale = unpack2x16float(mat.textures_uv.z);
    let uv_offset = unpack2x16float(mat.textures_uv.w);
    let uv = best_uv * uv_scale + uv_offset;
    let grad_x = vec2f(0.125, 0.0);
    let grad_y = vec2f(0.0, 0.125);

    albedo = mat.base_color_roughness.rgb;
    if (mat.textures_uv.x != 0u) {
      albedo *= sample(mat.textures_uv.x, uv, grad_x, grad_y).rgb;
    }
    albedo = clamp(albedo, vec3f(0.0), vec3f(0.95));

    emissive = mat.emissive_flags.rgb;
    if (mat.textures_uv.y != 0u) {
      emissive *= sample(mat.textures_uv.y, uv, grad_x, grad_y).rgb;
    }
    emissive = max(emissive, vec3f(0.0));
    roughness = saturate(mat.base_color_roughness.a);
  }

  let coord = vec3u(id.x, id.y, id.z);
  textureStore(global_sdf, coord, vec4f(best_d, emissive));
  textureStore(global_surface, coord, vec4f(sqrt(albedo), roughness));
  textureStore(global_instances, coord, vec4u(best_inst + 1u));
}
""";

    private static readonly IReadOnlyDictionary<string, int> InjectConstants =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["mesh_sdf_group"] = 0,
            ["mesh_sdf_binding"] = 2,
        };

    private readonly GpuSession _session;
    private readonly InstancePool _instances;
    private readonly MeshSdfPool _meshSdf;
    private readonly MaterialTable _materials;
    private readonly TexturePages _pages;
    private readonly TextureTable _textures;
    private readonly IGpuBindGroupLayout _group0Layout;
    private readonly IGpuPipelineLayout _pipelineLayout;
    private readonly CachedPipeline<IGpuComputePipeline> _injectPipe;
    private readonly IGpuBuffer _uniformBuffer;
    private IGpuTexture _sdfTexture = null!;
    private IGpuTexture _surfaceTexture = null!;
    private IGpuTexture _instancesTexture = null!;
    private (float X, float Y, float Z) _cameraPos;
    private (float X, float Y, float Z) _cameraForward;
    private float[] _cascadeRadii;
    private readonly byte[] _uniforms = new byte[UniformBytes];
    private readonly byte[] _builtUniforms = new byte[UniformBytes];
    private (int, int, int, int, int, IGpuBuffer, IGpuBuffer, IGpuComputePipeline)? _builtInputs;

    public int CascadeCount { get; private set; }
    public int Resolution { get; private set; }
    public IReadOnlyList<float> CascadeRadii => _cascadeRadii;
    public IGpuTexture SdfTexture => _sdfTexture;
    public IGpuTexture SurfaceTexture => _surfaceTexture;
    public IGpuBuffer UniformBuffer => _uniformBuffer;

    private static readonly ShaderLibrary LocalLibrary = new(
        "icicle_global_sdf_local",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = DdgiBinding.GlobalSdfWesl,
            ["./inject.wesl"] = InjectShader,
        });

    public GlobalSdf(GlobalSdfOptions options)
    {
        _session = options.Session;
        _instances = options.Instances;
        _meshSdf = options.MeshSdf;
        _materials = options.Materials;
        _pages = options.Pages;
        _textures = options.Textures;

        var device = _session.Device;
        CascadeCount = Math.Clamp(options.CascadeCount, 1, 4);
        Resolution = Math.Clamp(options.Resolution, 8, MaxResFor(CascadeCount));
        _cascadeRadii = NormalizeRadii(CascadeCount, options.CascadeRadii);

        var libraries = new ShaderLibraries();
        libraries.Add(InstancePool.Library);
        libraries.Add(MeshSdfPool.Library);
        libraries.Add(InstanceSdf.Library);
        libraries.Add(GiMaterialTable.Library);
        libraries.Add(_pages.Library);
        libraries.Add(LocalLibrary);

        _group0Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.gi.globalSdf.g0",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 2, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 3, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 4, Visibility = GpuShaderStage.Compute, StorageTexture = new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.Rgba16Float, ViewDimension = GpuTextureViewDimension.D3 } },
                new() { Binding = 5, Visibility = GpuShaderStage.Compute, StorageTexture = new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.Rgba8Unorm, ViewDimension = GpuTextureViewDimension.D3 } },
                new() { Binding = 6, Visibility = GpuShaderStage.Compute, StorageTexture = new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.R32Uint, ViewDimension = GpuTextureViewDimension.D3 } },
            ],
        });
        _pipelineLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.gi.globalSdf",
            BindGroupLayouts = [_group0Layout, _pages.Layout],
        });
        _injectPipe = _session.Pipelines.Compute(
            $"icicle.gi.global_sdf/{_session.Tier}",
            new ComputePipelineRequest(
                () => libraries.Link("icicle_global_sdf_local::inject", _session.Tier, device.Features, null, InjectConstants),
                new ComputePipelineState
                {
                    Label = "icicle.gi.global_sdf",
                    Layout = _pipelineLayout,
                    Compute = new ComputeStageState { EntryPoint = "inject" },
                }));
        _uniformBuffer = _session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = PublishedResources.GlobalSdfUniforms,
            Size = UniformBytes,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        CreateVolumes();
    }

    private int MaxResFor(int count) =>
        Math.Max(8, ((int)_session.Device.Limits.MaxTextureDimension3D / count / 4) * 4);

    private void CreateVolumes()
    {
        var ext = new GpuExtent3D((uint)(Resolution * CascadeCount), (uint)Resolution, (uint)Resolution);
        const GpuTextureUsage usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.StorageBinding | GpuTextureUsage.CopySrc;
        _sdfTexture = _session.CreateTexture(new GpuTextureDescriptor
        {
            Label = PublishedResources.GlobalSdf,
            Dimension = GpuTextureDimension.D3,
            Format = GpuTextureFormat.Rgba16Float,
            Size = ext,
            Usage = usage,
        });
        _surfaceTexture = _session.CreateTexture(new GpuTextureDescriptor
        {
            Label = PublishedResources.GlobalSurface,
            Dimension = GpuTextureDimension.D3,
            Format = GpuTextureFormat.Rgba8Unorm,
            Size = ext,
            Usage = usage,
        });
        _instancesTexture = _session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.globalInstances",
            Dimension = GpuTextureDimension.D3,
            Format = GpuTextureFormat.R32Uint,
            Size = ext,
            Usage = usage,
        });
    }

    private static float[] NormalizeRadii(int count, IReadOnlyList<float>? input)
    {
        var result = new float[count];
        for (var i = 0; i < count; i++)
        {
            var v = input is not null && i < input.Count ? input[i] : 0f;
            result[i] = v > 0f ? v : (i < DefaultRadii.Length ? DefaultRadii[i] : 8f * MathF.Pow(3f, i));
        }
        return result;
    }

    public void Update((float X, float Y, float Z) cameraPos, (float X, float Y, float Z) cameraForward = default)
    {
        _cameraPos = cameraPos;
        _cameraForward = cameraForward;
    }

    public void Reconfigure(int cascadeCount, int resolution, IReadOnlyList<float>? cascadeRadii)
    {
        var nextCount = Math.Clamp(cascadeCount, 1, 4);
        var nextRes = Math.Clamp(resolution, 8, MaxResFor(nextCount));
        var nextRadii = NormalizeRadii(nextCount, cascadeRadii);
        var dimsChanged = nextCount != CascadeCount || nextRes != Resolution;
        CascadeCount = nextCount;
        Resolution = nextRes;
        _cascadeRadii = nextRadii;
        if (dimsChanged)
        {
            _sdfTexture.Destroy();
            _sdfTexture.Dispose();
            _surfaceTexture.Destroy();
            _surfaceTexture.Dispose();
            _instancesTexture.Destroy();
            _instancesTexture.Dispose();
            CreateVolumes();
            _builtInputs = null;
        }
    }

    private void WriteUniforms()
    {
        var bytes = _uniforms.AsSpan();
        var u32 = MemoryMarshal.Cast<byte, uint>(bytes);
        var f32 = MemoryMarshal.Cast<byte, float>(bytes);
        u32[0] = (uint)CascadeCount;
        u32[1] = (uint)Resolution;
        u32[2] = (uint)_instances.Length;
        for (var c = 0; c < 4; c++)
        {
            var radius = _cascadeRadii[Math.Min(c, _cascadeRadii.Length - 1)];
            var voxelSize = (2f * radius) / Resolution;
            var snap = 4f * voxelSize;
            var shift = 0.45f * radius;
            var ox = MathF.Round((_cameraPos.X + _cameraForward.X * shift) / snap) * snap;
            var oy = MathF.Round((_cameraPos.Y + _cameraForward.Y * shift * 0.5f) / snap) * snap;
            var oz = MathF.Round((_cameraPos.Z + _cameraForward.Z * shift) / snap) * snap;
            var b = 4 + c * 4;
            f32[b] = ox;
            f32[b + 1] = oy;
            f32[b + 2] = oz;
            f32[b + 3] = voxelSize;
            f32[20 + c] = c == 0 ? 0f : voxelSize;
        }
        _session.Device.Queue.WriteBuffer(_uniformBuffer, 0, bytes);
    }

    public GlobalSdfGraphHandles Record(IGraphBuilder graph, bool markOutputs = false)
    {
        // Publishing an unwritten volume would make consumers sample garbage instead of treating GI as absent.
        if (_injectPipe.Pipeline is null) return default;
        WriteUniforms();
        var uniforms = graph.ImportBuffer(PublishedResources.GlobalSdfUniforms, _uniformBuffer);
        var instGpu = _instances.Upload(_session);
        var instBuf = graph.ImportBuffer("icicle.gi.instances", instGpu);
        var sdfPoolBuf = graph.ImportBuffer("icicle.gi.meshSdf", _meshSdf.Buffer);
        var giMatBuf = graph.ImportBuffer("icicle.gi.materials", _materials.GiMaterials.Upload(_session));
        var texTableBuf = graph.ImportBuffer("icicle.gi.texturePages", _textures.Upload(_session));
        var sdfTex = graph.ImportTexture(PublishedResources.GlobalSdf, _sdfTexture);
        var surfTex = graph.ImportTexture(PublishedResources.GlobalSurface, _surfaceTexture);
        var instTex = graph.ImportTexture("icicle.globalInstances", _instancesTexture);

        var gx = (uint)((Resolution * CascadeCount + 3) / 4);
        var gyz = (uint)((Resolution + 3) / 4);
        var device = _session.Device;

        // The volumes depend only on these inputs; while none changed, last frame's voxels are still exact.
        var inputs = (_instances.Revision, _meshSdf.Revision, _materials.GiMaterials.Revision, _textures.Revision, _pages.Revision,
            instGpu, _meshSdf.Buffer, _injectPipe.Pipeline);
        if (_builtInputs != inputs || !_uniforms.AsSpan().SequenceEqual(_builtUniforms))
        {
            graph.ComputePass(
                "gi.global_sdf",
                new PassDeclaration
                {
                    Reads =
                    [
                        GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                        GraphAccess.Read(instBuf, GraphBufferUsage.Storage),
                        GraphAccess.Read(sdfPoolBuf, GraphBufferUsage.Storage),
                        GraphAccess.Read(giMatBuf, GraphBufferUsage.Storage),
                        GraphAccess.Read(texTableBuf, GraphBufferUsage.Storage),
                    ],
                    Writes =
                    [
                        GraphAccess.Write(sdfTex, GraphTextureUsage.Storage),
                        GraphAccess.Write(surfTex, GraphTextureUsage.Storage),
                        GraphAccess.Write(instTex, GraphTextureUsage.Storage),
                    ],
                },
                (pass, r) =>
                {
                    var pipe = _injectPipe.Pipeline;
                    if (pipe is null) return;
                    var g0 = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                    {
                        Label = "icicle.gi.globalSdf.g0",
                        Layout = _group0Layout,
                        Entries =
                        [
                            GpuBindGroupEntry.FromBuffer(0, r.Buffer(uniforms)),
                            GpuBindGroupEntry.FromBuffer(1, r.Buffer(instBuf)),
                            GpuBindGroupEntry.FromBuffer(2, r.Buffer(sdfPoolBuf)),
                            GpuBindGroupEntry.FromBuffer(3, r.Buffer(giMatBuf)),
                            GpuBindGroupEntry.FromTextureView(4, r.Texture(sdfTex).CreateView()),
                            GpuBindGroupEntry.FromTextureView(5, r.Texture(surfTex).CreateView()),
                            GpuBindGroupEntry.FromTextureView(6, r.Texture(instTex).CreateView()),
                        ],
                    }));
                    pass.SetPipeline(pipe);
                    pass.SetBindGroup(0, g0);
                    pass.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(texTableBuf)));
                    pass.DispatchWorkgroups(gx, gyz, gyz);
                    _builtInputs = inputs;
                    _uniforms.CopyTo(_builtUniforms, 0);
                });
        }

        graph.Publish(PublishedResources.GlobalSdf, sdfTex);
        graph.Publish(PublishedResources.GlobalSurface, surfTex);
        graph.Publish(PublishedResources.GlobalSdfUniforms, uniforms);
        if (markOutputs)
        {
            graph.Output(sdfTex);
            graph.Output(surfTex);
        }
        return new GlobalSdfGraphHandles(
            _injectPipe.Pipeline is not null,
            sdfTex,
            surfTex,
            uniforms,
            instTex,
            instBuf,
            sdfPoolBuf);
    }

    public Task ReadyAsync() => _session.Pipelines.ReadyAsync();

    public void Dispose()
    {
        _sdfTexture.Destroy();
        _sdfTexture.Dispose();
        _surfaceTexture.Destroy();
        _surfaceTexture.Dispose();
        _instancesTexture.Destroy();
        _instancesTexture.Dispose();
        _uniformBuffer.Destroy();
        _uniformBuffer.Dispose();
        _group0Layout.Dispose();
        _pipelineLayout.Dispose();
    }
}
