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
import icicle_instance_sdf::instance_sdf;
import icicle_gi_material::GiMaterial;
import icicle_texture::sample;
import icicle_global_sdf_local::GlobalSdfUniforms;

@group(0) @binding(0) var<uniform> cfg: GlobalSdfUniforms;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;
@group(0) @binding(3) var<storage, read> gi_materials: array<GiMaterial>;
@group(0) @binding(4) var global_sdf: texture_storage_3d<rgba16float, write>;
@group(0) @binding(5) var global_surface: texture_storage_3d<rgba8unorm, write>;
@group(0) @binding(6) var global_instances: texture_storage_3d<r32uint, write>;

@compute @workgroup_size(4, 4, 4) fn inject(@builtin(global_invocation_id) id: vec3u) {
  let n = cfg.info.y;
  let cascade_count = cfg.info.x;
  if (id.x >= n * cascade_count || id.y >= n || id.z >= n) { return; }

  let cascade = id.x / n;
  let vx = id.x - cascade * n;
  let c = cfg.cascades[cascade];
  let voxel_size = c.w;
  let world_p = c.xyz + (vec3f(f32(vx), f32(id.y), f32(id.z)) + 0.5 - 0.5 * f32(n)) * voxel_size;
  let min_radius = cfg.min_radii[cascade];

  var best_d = 0.5 * f32(n) * voxel_size;
  var best_inst = 0xffffffffu;
  var best_uv = vec2f(0.0);

  let inst_count = cfg.info.z;
  for (var i = 0u; i < inst_count; i++) {
    let inst = instances[i];
    if (inst.cluster_count == 0u || inst.sdf_id == 0u) { continue; }

    let sx = length(vec3f(inst.world[0].x, inst.world[1].x, inst.world[2].x));
    let sy = length(vec3f(inst.world[0].y, inst.world[1].y, inst.world[2].y));
    let sz = length(vec3f(inst.world[0].z, inst.world[1].z, inst.world[2].z));
    let world_r = inst.bounds.w * max(sx, max(sy, sz));
    if (world_r < min_radius) { continue; }

    let world_center = vec4f(inst.bounds.xyz, 1.0) * inst.world;
    if (length(world_p - world_center) - world_r >= max(best_d, 0.0)) { continue; }

    let hit = instance_sdf(inst, world_p);
    if (!hit.valid) { continue; }
    let world_d = hit.distance;

    var take = false;
    if (best_d < 0.0 && world_d < 0.0) {
      if (world_d > best_d) { take = true; }
    } else if (world_d < best_d) {
      take = true;
    }
    if (take) {
      best_d = world_d;
      best_inst = i;
      best_uv = hit.uv;
    }
  }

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
        }) { Trusted = true };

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
        }
    }

    private void WriteUniforms()
    {
        var bytes = new byte[UniformBytes];
        var u32 = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
        var f32 = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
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
        WriteUniforms();
        var uniforms = graph.ImportBuffer(PublishedResources.GlobalSdfUniforms, _uniformBuffer);
        var instBuf = graph.ImportBuffer("icicle.gi.instances", _instances.Upload(_session));
        var sdfPoolBuf = graph.ImportBuffer("icicle.gi.meshSdf", _meshSdf.Buffer);
        var giMatBuf = graph.ImportBuffer("icicle.gi.materials", _materials.GiMaterials.Upload(_session));
        var texTableBuf = graph.ImportBuffer("icicle.gi.texturePages", _textures.Upload(_session));
        var sdfTex = graph.ImportTexture(PublishedResources.GlobalSdf, _sdfTexture);
        var surfTex = graph.ImportTexture(PublishedResources.GlobalSurface, _surfaceTexture);
        var instTex = graph.ImportTexture("icicle.globalInstances", _instancesTexture);

        var gx = (uint)((Resolution * CascadeCount + 3) / 4);
        var gyz = (uint)((Resolution + 3) / 4);
        var device = _session.Device;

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
            });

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
