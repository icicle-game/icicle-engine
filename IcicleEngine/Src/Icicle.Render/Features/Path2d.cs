using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.Features;

public sealed record Path2dOptions
{
    public required GpuSession Session { get; init; }
    public required SpritePool Pool { get; init; }
    public required RenderViews Views { get; init; }
    public required TexturePages Pages { get; init; }
    public required TextureTable Textures { get; init; }
    public IEnumerable<ShadingModelDefinition>? Models { get; init; }
}

/// <summary>
/// The default 2D Render Path (<c>icicle.2d</c>): <c>icicle.spritePool</c> uploads sprite records once a frame,
/// <c>icicle.sprite.cull</c> performs 4-kernel GPU frustum culling &amp; prefix-sum compaction preserving Sort Key order,
/// and <c>icicle.transparent2d</c> renders premultiplied segments + Pick IDs (<c>0x80000000u | (slot + 1u)</c>).
/// </summary>
public sealed class Path2dRenderer : IDisposable
{
    public const string PathId = "icicle.2d";
    public const uint SpritePickBit = 0x8000_0000u;
    private const uint WorkgroupSize = 256u;
    private const string PassName = "transparent2d";

    public static readonly MaterialPass Transparent2dPass = new() { Id = "icicle.transparent2d" };

    public static RenderPath DefaultPath { get; } = new(
        PathId,
        [
            "icicle.sprite.cull",
            "icicle.transparent2d",
            "icicle.tonemap",
            "icicle.view_mode",
            "icicle.grid",
            "icicle.highlight",
            "icicle.debug_draw",
        ],
        new Dictionary<string, object?>(StringComparer.Ordinal) { ["postProcess"] = false });

    private const string LibWesl = """
const flip_x = 1u;
const flip_y = 2u;

struct Sprite {
  transform: mat3x4f,
  color: vec4f,
  rect: vec4f,
  size: vec2f,
  anchor: vec2f,
  texture: u32,
  material: u32,
  flags: u32,
}

struct SpriteView {
  clip_from_world: mat4x4f,
  count: u32,
  segments: u32,
}

fn corner(k: u32) -> vec2f {
  return vec2f(f32(k & 1u), f32(k >> 1u));
}

fn world_position(s: Sprite, c: vec2f) -> vec3f {
  return vec4f((c - s.anchor) * s.size, 0.0, 1.0) * s.transform;
}

fn clip_position(s: Sprite, c: vec2f, clip_from_world: mat4x4f) -> vec4f {
  return clip_from_world * vec4f(world_position(s, c), 1.0);
}
""";

    private const string CullWesl = """
import icicle_sprite::{Sprite, SpriteView, clip_position, corner};

struct Segment { first: u32, count: u32 }

@group(0) @binding(0) var<storage, read> sprites: array<Sprite>;
@group(0) @binding(1) var<storage, read> sorted: array<u32>;
@group(0) @binding(2) var<storage, read> segments: array<Segment>;
@group(0) @binding(3) var<uniform> view: SpriteView;
@group(0) @binding(4) var<storage, read_write> visible: array<u32>;
@group(0) @binding(5) var<storage, read_write> offsets: array<u32>;
@group(0) @binding(6) var<storage, read_write> draws: array<u32>;
@group(0) @binding(7) var<storage, read_write> blocks: array<u32>;

const size = 256u;
var<workgroup> scan: array<u32, size>;

fn in_view(s: Sprite) -> bool {
  var below = vec3(true);
  var above = vec3(true);
  for (var k = 0u; k < 4u; k++) {
    let p = clip_position(s, corner(k), view.clip_from_world);
    below = below & (p.xyz < vec3f(-p.w, -p.w, 0.0));
    above = above & (p.xyz > vec3f(p.w));
  }
  return !any(below) && !any(above);
}

fn workgroup_scan(t: u32, value: u32) -> u32 {
  scan[t] = value;
  workgroupBarrier();
  for (var d = 1u; d < size; d <<= 1u) {
    var add = 0u;
    if (t >= d) { add = scan[t - d]; }
    workgroupBarrier();
    scan[t] += add;
    workgroupBarrier();
  }
  return scan[t];
}

@compute @workgroup_size(size) fn mark(
  @builtin(workgroup_id) block: vec3u,
  @builtin(local_invocation_index) t: u32,
) {
  let i = block.x * size + t;
  var keep = 0u;
  if (i < view.count && in_view(sprites[sorted[i]])) { keep = 1u; }
  let counted = workgroup_scan(t, keep);
  if (i < view.count) { offsets[i] = counted; }
  if (t == size - 1u) { blocks[block.x] = counted; }
}

@compute @workgroup_size(size) fn scan_blocks(@builtin(local_invocation_index) t: u32) {
  let n = (view.count + size - 1u) / size;
  var total = 0u;
  for (var start = 0u; start < n; start += size) {
    let b = start + t;
    var value = 0u;
    if (b < n) { value = blocks[b]; }
    let counted = workgroup_scan(t, value);
    if (b < n) { blocks[b] = total + counted - value; }
    total += scan[size - 1u];
    workgroupBarrier();
  }
  if (t == 0u) { offsets[view.count] = total; }
}

@compute @workgroup_size(size) fn pack(
  @builtin(workgroup_id) block: vec3u,
  @builtin(local_invocation_index) t: u32,
) {
  let i = block.x * size + t;
  var counted = 0u;
  if (i < view.count) { counted = offsets[i]; }
  scan[t] = counted;
  workgroupBarrier();
  if (i >= view.count) { return; }
  var before = 0u;
  if (t > 0u) { before = scan[t - 1u]; }
  let at = blocks[block.x] + before;
  offsets[i] = at;
  if (counted > before) { visible[at] = sorted[i]; }
}

@if(icicle_tier_t0) fn first_instance(first: u32) -> u32 { return 0u; }
@else fn first_instance(first: u32) -> u32 { return first; }

@compute @workgroup_size(size) fn write_draws(@builtin(global_invocation_id) id: vec3u) {
  let s = id.x;
  if (s >= view.segments) { return; }
  let first = offsets[segments[s].first];
  draws[4u * s] = 6u;
  draws[4u * s + 1u] = offsets[segments[s].first + segments[s].count] - first;
  draws[4u * s + 2u] = 0u;
  draws[4u * s + 3u] = first_instance(first);
  let bases = (view.segments * 4u + 63u) / 64u * 64u;
  draws[bases + 64u * s] = first;
}
""";

    private const string DrawWesl = """
import icicle_sprite::{Sprite, SpriteView, corner, flip_x, flip_y, world_position};
import icicle_texture::sample;
import icicle::shading::SurfaceInput;

@group(0) @binding(0) var<storage, read> sprites: array<Sprite>;
@group(0) @binding(1) var<storage, read> visible: array<u32>;
@group(0) @binding(2) var<uniform> view: SpriteView;
@if(icicle_tier_t0) @group(2) @binding(0) var<uniform> segment_base: u32;

@if(icicle_tier_t0) fn base() -> u32 { return segment_base; }
@else fn base() -> u32 { return 0u; }

struct Varyings {
  @builtin(position) position: vec4f,
  @location(0) world: vec3f,
  @location(1) uv: vec2f,
  @location(2) @interpolate(flat) slot: u32,
}

fn vertex(v: u32, i: u32) -> Varyings {
  var quad = array(0u, 1u, 2u, 2u, 1u, 3u);
  let slot = visible[base() + i];
  let s = sprites[slot];
  let c = corner(quad[v]);
  var uv = vec2f(c.x, 1.0 - c.y);
  if ((s.flags & flip_x) != 0u) { uv.x = 1.0 - uv.x; }
  if ((s.flags & flip_y) != 0u) { uv.y = 1.0 - uv.y; }
  let world = world_position(s, c);
  return Varyings(view.clip_from_world * vec4f(world, 1.0), world, s.rect.xy + uv * s.rect.zw, slot);
}

fn surface_input(in: Varyings, front: bool) -> SurfaceInput {
  let s = sprites[in.slot];
  let ddx = dpdx(in.uv);
  let ddy = dpdy(in.uv);
  let n = normalize(vec4f(0.0, 0.0, 1.0, 0.0) * s.transform);
  let t = normalize(vec4f(1.0, 0.0, 0.0, 0.0) * s.transform);
  let color = sample(s.texture, in.uv, ddx, ddy) * s.color;
  return SurfaceInput(in.world, select(-n, n, front), vec4f(t, 1.0), in.uv, ddx, ddy, vec2f(0.0), vec2f(0.0), vec2f(0.0), color, in.slot, front);
}
""";

    private const string EntryWesl = """
import icicle_sprite::draw::{sprites, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
import icicle::gi::set_hemisphere;

@if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {
  let h = header(material);
  if (model::coverage(params::load(h.params), input) < h.alpha_cutoff) { discard; }
}
@if(!icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i);
}

struct Out {
  @location(0) color: vec4f,
  @location(1) id: u32,
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> Out {
  let input = surface_input(in, front);
  let material = sprites[in.slot].material;
  alpha_test(input, material);
  let h = header(material);
  let s = model::surface(params::load(h.params), input);
  set_hemisphere(vec3f(1.0), vec3f(1.0));
  let c = model::resolve(s, model::indirect(s, input.normal), input.normal);
  let color = vec4f(c.rgb * c.a, select(c.a, 0.0, h.additive));
  if (all(color == vec4f(0.0))) { discard; }
  return Out(color, 0x80000000u | (in.slot + 1u));
}
""";

    private static ShaderLibrary BuildSpriteLibrary(IEnumerable<ShadingModelDefinition> models)
    {
        var modules = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = LibWesl,
            ["./cull.wesl"] = CullWesl,
            ["./draw.wesl"] = DrawWesl,
        };
        var allTrusted = true;
        foreach (var model in models)
        {
            if (!model.IsTrusted) allTrusted = false;
            modules[$"./{PassName}/{MaterialSchema.SnakeCase(model.Id)}.wesl"] =
                $"import {model.Shader.Module} as model;\nimport {model.ParamsLibrary.Name} as params;\n{EntryWesl}";
        }
        return ShaderLibrary.GetOrAdd("icicle_sprite", modules, trusted: allTrusted);
    }

    private static ulong BasesAt(int segments) => (ulong)(((16 * segments + 255) / 256) * 256);

    private static bool SpriteInView(ReadOnlySpan<float> f32, int at, ReadOnlySpan<float> clip)
    {
        var width = f32[at + SpritePool.WordSize];
        var height = f32[at + SpritePool.WordSize + 1];
        var ax = f32[at + SpritePool.WordAnchor];
        var ay = f32[at + SpritePool.WordAnchor + 1];
        bool bx = true, by = true, bz = true;
        bool ux = true, uy = true, uz = true;
        for (var k = 0; k < 4; k++)
        {
            var lx = ((k & 1) - ax) * width;
            var ly = ((k >> 1) - ay) * height;
            var wx = f32[at + 0] * lx + f32[at + 1] * ly + f32[at + 3];
            var wy = f32[at + 4] * lx + f32[at + 5] * ly + f32[at + 7];
            var wz = f32[at + 8] * lx + f32[at + 9] * ly + f32[at + 11];
            var x = clip[0] * wx + clip[4] * wy + clip[8] * wz + clip[12];
            var y = clip[1] * wx + clip[5] * wy + clip[9] * wz + clip[13];
            var z = clip[2] * wx + clip[6] * wy + clip[10] * wz + clip[14];
            var w = clip[3] * wx + clip[7] * wy + clip[11] * wz + clip[15];
            bx &= x < -w;
            by &= y < -w;
            bz &= z < 0f;
            ux &= x > w;
            uy &= y > w;
            uz &= z > w;
        }
        return !(bx || by || bz) && !(ux || uy || uz);
    }

    private readonly GpuSession _session;
    private readonly SpritePool _pool;
    private readonly RenderViews _views;
    private readonly TexturePages _pages;
    private readonly TextureTable _textures;
    private readonly Dictionary<string, ShadingModelDefinition> _byId = new(StringComparer.Ordinal);
    private readonly ShaderLibraries _libraries = new();
    private readonly IGpuBindGroupLayout _cullLayout;
    private readonly IGpuPipelineLayout _cullPipelineLayout;
    private readonly IGpuBindGroupLayout _spritesLayout;
    private readonly IGpuBindGroupLayout _baseLayout;
    private readonly IGpuBindGroupLayout _emptyLayout;
    private readonly IGpuBindGroup _emptyGroup;
    private readonly IGpuPipelineLayout _drawLayout;
    private readonly DdgiBindResources _giRes;
    private readonly CachedPipeline<IGpuComputePipeline>[] _culling;
    private readonly Dictionary<string, CachedPipeline<IGpuRenderPipeline>> _pipelines = new(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, int> LinkConstants = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["materials_group"] = 0,
        ["materials_binding"] = 3,
    };

    private static readonly GpuBlendComponent Over = new(
        GpuBlendOperation.Add,
        GpuBlendFactor.One,
        GpuBlendFactor.OneMinusSrcAlpha);

    public MaterialTable Materials { get; }
    public IReadOnlyList<IRenderFeature> Features { get; }

    public Path2dRenderer(Path2dOptions options)
    {
        _session = options.Session;
        _pool = options.Pool;
        _views = options.Views;
        _pages = options.Pages;
        _textures = options.Textures;

        _byId[BuiltInShadingModels.Unlit.Id] = BuiltInShadingModels.Unlit;
        if (options.Models is not null)
        {
            foreach (var m in options.Models) _byId[m.Id] = m;
        }

        var modelList = _byId.Values.ToArray();
        Materials = new MaterialTable(modelList, [Transparent2dPass], _textures);
        Materials.Add(MaterialCodec.Read(new JsonObject { ["shadingModel"] = "icicle.unlit@1" }, [BuiltInShadingModels.Unlit]));

        _pool.DrawBucket = mat => Materials.DrawBucketOf((int)mat, 0) ?? -1;
        _pool.TextureSize = tex => _textures.SizeOf(_pool.TextureHandle(tex));
        var imageHandles = new Dictionary<uint, uint>();
        _pool.ImageHandle = img =>
        {
            if (!imageHandles.TryGetValue(img, out var h))
            {
                h = _textures.HandleOf($"icicle.image:{img}");
                imageHandles[img] = h;
            }
            return h;
        };

        _libraries.Add(BuiltInShadingModels.IcicleLibrary);
        _libraries.Add(MaterialTable.Library);
        _libraries.Add(_pages.Library);
        _libraries.Add(BuildSpriteLibrary(modelList));
        foreach (var m in modelList)
        {
            _libraries.Add(m.ParamsLibrary);
            _libraries.Add(m.Shader.Library);
        }

        var device = _session.Device;
        var tier = _session.Tier;

        static GpuBindGroupLayoutEntry RoStorage(uint b, GpuShaderStage vis) => new()
        {
            Binding = b,
            Visibility = vis,
            Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage },
        };
        static GpuBindGroupLayoutEntry RwStorage(uint b, GpuShaderStage vis) => new()
        {
            Binding = b,
            Visibility = vis,
            Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage },
        };

        _cullLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.sprite.cull",
            Entries =
            [
                RoStorage(0, GpuShaderStage.Compute),
                RoStorage(1, GpuShaderStage.Compute),
                RoStorage(2, GpuShaderStage.Compute),
                new() { Binding = 3, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                RwStorage(4, GpuShaderStage.Compute),
                RwStorage(5, GpuShaderStage.Compute),
                RwStorage(6, GpuShaderStage.Compute),
                RwStorage(7, GpuShaderStage.Compute),
            ],
        });
        _cullPipelineLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_cullLayout] });

        _spritesLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.transparent2d.sprites",
            Entries =
            [
                RoStorage(0, GpuShaderStage.Vertex | GpuShaderStage.Fragment),
                RoStorage(1, GpuShaderStage.Vertex),
                new() { Binding = 2, Visibility = GpuShaderStage.Vertex, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                RoStorage(3, GpuShaderStage.Fragment),
            ],
        });
        _baseLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.transparent2d.segmentBase",
            Entries = [new() { Binding = 0, Visibility = GpuShaderStage.Vertex, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } }],
        });
        _emptyLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.transparent2d.empty",
            Entries = [],
        });
        _emptyGroup = device.CreateBindGroup(new GpuBindGroupDescriptor { Layout = _emptyLayout, Entries = [] });
        _giRes = DdgiBinding.GetResources(_session);
        _drawLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            BindGroupLayouts =
            [
                _spritesLayout,
                _pages.Layout,
                tier == CapabilityTier.T0 ? _baseLayout : _emptyLayout,
                _giRes.Layout,
            ],
        });

        string[] cullEntries = ["mark", "scan_blocks", "pack", "write_draws"];
        _culling = new CachedPipeline<IGpuComputePipeline>[cullEntries.Length];
        for (var i = 0; i < cullEntries.Length; i++)
        {
            var ep = cullEntries[i];
            _culling[i] = _session.Pipelines.Compute(
                $"icicle.sprite.cull/{ep}/{tier}",
                new ComputePipelineRequest(
                    () => Link("icicle_sprite::cull"),
                    new ComputePipelineState
                    {
                        Label = $"icicle.sprite.cull.{ep}",
                        Layout = _cullPipelineLayout,
                        Compute = new ComputeStageState { EntryPoint = ep },
                    }));
        }

        Features =
        [
            new DelegateFrameFeature(
                "icicle.spritePool",
                publishes: [PublishedResources.SpritePool, PublishedResources.SortedSprites, PublishedResources.SpriteSegments],
                setup: graph =>
                {
                    var bufs = _pool.Upload(_session);
                    graph.Publish(PublishedResources.SpritePool, graph.ImportBuffer("spritePool", bufs.Records));
                    graph.Publish(PublishedResources.SortedSprites, graph.ImportBuffer("sortedSprites", bufs.Sorted));
                    graph.Publish(PublishedResources.SpriteSegments, graph.ImportBuffer("spriteSegments", bufs.Segments));
                }),
            new DelegateViewFeature(
                "icicle.sprite.cull",
                publishes: [PublishedResources.VisibleSprites, PublishedResources.SpriteDraws, PublishedResources.SpriteView],
                setup: SetupCull),
            new DelegateViewFeature(
                "icicle.transparent2d",
                publishes: [PublishedResources.SceneColor, PublishedResources.SceneId],
                setup: SetupTransparent2d),
        ];
    }

    public ShaderSource Link(string root, IReadOnlyDictionary<string, bool>? conditions = null) =>
        _libraries.Link(root, _session.Tier, _session.Device.Features, conditions, LinkConstants);

    public CachedPipeline<IGpuRenderPipeline>? PipelineOf(int bucket)
    {
        if (bucket < 0 || bucket >= Materials.DrawBucketSpecs.Count) return null;
        var spec = Materials.DrawBucketSpecs[bucket];
        if (_pipelines.TryGetValue(spec.Key, out var cached)) return cached;

        var model = _byId[spec.ModelId];
        var snake = MaterialSchema.SnakeCase(model.Id);
        var conditions = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["icicle_alpha_mask"] = spec.AlphaMode == AlphaMode.Mask,
        };
        foreach (var name in model.Switches)
            conditions[$"{snake}_{MaterialSchema.SnakeCase(name)}"] = spec.Switches.Contains(name, StringComparer.Ordinal);

        cached = _session.Pipelines.Render(
            $"{spec.Key}/{_session.Tier}",
            new RenderPipelineRequest(
                () => Link($"icicle_sprite::{PassName}::{snake}", conditions),
                new RenderPipelineState
                {
                    Label = spec.Key,
                    Layout = _drawLayout,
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
                            new GpuColorTargetState { Format = GpuTextureFormat.R32Uint },
                        ],
                    },
                }));
        _pipelines[spec.Key] = cached;
        return cached;
    }

    private IGpuBindGroup BindBuffers(IPassResources r, IGpuBindGroupLayout layout, params GpuBindGroupEntry[] entries) =>
        r.TrackTransient(_session.Device.CreateBindGroup(new GpuBindGroupDescriptor { Layout = layout, Entries = entries }));

    private int[] SampledImages(CameraView view)
    {
        var images = _views.Targets.Images;
        if (images is null || images.Count == 0) return [];
        var byHandle = new Dictionary<uint, int>(images.Count);
        foreach (var imgId in images.Keys)
            byHandle[_textures.HandleOf($"icicle.image:{imgId}")] = imgId;

        var records = _pool.Records;
        var f32 = MemoryMarshal.Cast<uint, float>(records);
        var clip = CameraComponents.ClipFromWorld(view);
        var found = new HashSet<int>();
        foreach (var slot in _pool.Sorted.Slots)
        {
            var at = slot * SpritePool.RecordWords;
            var hasNew = false;
            var hasOwn = byHandle.TryGetValue(records[at + SpritePool.WordTexture], out var ownImg);
            if (hasOwn && !found.Contains(ownImg)) hasNew = true;
            var matImgs = Materials.Images.TryGetValue((int)records[at + SpritePool.WordMaterial], out var ml) ? ml : null;
            if (!hasNew && matImgs is not null)
            {
                foreach (var mi in matImgs)
                {
                    if (!found.Contains(mi)) { hasNew = true; break; }
                }
            }
            if (!hasNew || !SpriteInView(f32, at, clip)) continue;
            if (hasOwn) found.Add(ownImg);
            if (matImgs is not null)
            {
                foreach (var mi in matImgs) found.Add(mi);
            }
        }
        return [.. found];
    }

    private void SetupCull(IGraphBuilder graph, ViewContext context)
    {
        var view = CameraView.FromContext(context);
        var count = _pool.Sorted.Slots.Count;
        var segments = _pool.Sorted.Segments.Count;
        var blockCount = (uint)((count + (int)WorkgroupSize - 1) / (int)WorkgroupSize);

        var visible = graph.CreateBuffer("visibleSprites", new GraphBufferDescriptor((ulong)(4 * Math.Max(1, count))));
        var offsets = graph.CreateBuffer("spriteOffsets", new GraphBufferDescriptor((ulong)(4 * (count + 1))));
        var blocks = graph.CreateBuffer("spriteBlocks", new GraphBufferDescriptor((ulong)(4 * Math.Max(1u, blockCount))));
        var draws = graph.CreateBuffer("spriteDraws", new GraphBufferDescriptor(BasesAt(segments) + 256ul * (ulong)Math.Max(1, segments)));

        var data = new byte[80];
        var clip = CameraComponents.ClipFromWorld(view);
        MemoryMarshal.AsBytes(clip.AsSpan(0, 16)).CopyTo(data.AsSpan(0, 64));
        var headerU32 = MemoryMarshal.Cast<byte, uint>(data.AsSpan(64, 16));
        headerU32[0] = (uint)count;
        headerU32[1] = (uint)segments;
        var uniform = graph.UploadBuffer("spriteView", data);

        var records = graph.Published<GraphBuffer>(PublishedResources.SpritePool);
        var sorted = graph.Published<GraphBuffer>(PublishedResources.SortedSprites);
        var segmentTable = graph.Published<GraphBuffer>(PublishedResources.SpriteSegments);

        graph.ComputePass(
            "cull",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(records, GraphBufferUsage.Storage),
                    GraphAccess.Read(sorted, GraphBufferUsage.Storage),
                    GraphAccess.Read(segmentTable, GraphBufferUsage.Storage),
                    GraphAccess.Read(uniform, GraphBufferUsage.Uniform),
                ],
                Writes =
                [
                    GraphAccess.Write(visible, GraphBufferUsage.Storage),
                    GraphAccess.Write(offsets, GraphBufferUsage.Storage),
                    GraphAccess.Write(draws, GraphBufferUsage.Storage),
                    GraphAccess.Write(blocks, GraphBufferUsage.Storage),
                ],
            },
            (pass, r) =>
            {
                var mark = _culling[0].Pipeline;
                var scan = _culling[1].Pipeline;
                var pack = _culling[2].Pipeline;
                var writeDraws = _culling[3].Pipeline;
                if (mark is null || scan is null || pack is null || writeDraws is null || segments == 0) return;

                pass.SetBindGroup(0, BindBuffers(r, _cullLayout,
                    GpuBindGroupEntry.FromBuffer(0, r.Buffer(records)),
                    GpuBindGroupEntry.FromBuffer(1, r.Buffer(sorted)),
                    GpuBindGroupEntry.FromBuffer(2, r.Buffer(segmentTable)),
                    GpuBindGroupEntry.FromBuffer(3, r.Buffer(uniform)),
                    GpuBindGroupEntry.FromBuffer(4, r.Buffer(visible)),
                    GpuBindGroupEntry.FromBuffer(5, r.Buffer(offsets)),
                    GpuBindGroupEntry.FromBuffer(6, r.Buffer(draws)),
                    GpuBindGroupEntry.FromBuffer(7, r.Buffer(blocks))));

                pass.SetPipeline(mark);
                pass.DispatchWorkgroups(blockCount);
                pass.SetPipeline(scan);
                pass.DispatchWorkgroups(1);
                pass.SetPipeline(pack);
                pass.DispatchWorkgroups(blockCount);
                pass.SetPipeline(writeDraws);
                pass.DispatchWorkgroups((uint)((segments + (int)WorkgroupSize - 1) / (int)WorkgroupSize));
            });

        graph.Publish(PublishedResources.VisibleSprites, visible);
        graph.Publish(PublishedResources.SpriteDraws, draws);
        graph.Publish(PublishedResources.SpriteView, uniform);
    }

    private void SetupTransparent2d(IGraphBuilder graph, ViewContext context)
    {
        var view = CameraView.FromContext(context);
        var segments = _pool.Sorted.Segments.ToArray();
        var drawn = new CachedPipeline<IGpuRenderPipeline>?[segments.Length];
        for (var i = 0; i < segments.Length; i++) drawn[i] = PipelineOf(segments[i].Bucket);

        uint[] size = [(uint)view.Viewport.Width, (uint)view.Viewport.Height];
        var cc = view.ClearColor;
        var clear = cc is { Length: >= 4 } ? new GpuColor(cc[0], cc[1], cc[2], cc[3]) : new GpuColor(0, 0, 0, 0);
        var color = graph.CreateTexture("sceneColor", new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.Rgba16Float,
            Size = size,
            ClearColor = clear,
        });
        var id = graph.CreateTexture(PublishedResources.SceneId, new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.R32Uint,
            Size = size,
        });

        var records = graph.Published<GraphBuffer>(PublishedResources.SpritePool);
        var visible = graph.Published<GraphBuffer>(PublishedResources.VisibleSprites);
        var draws = graph.Published<GraphBuffer>(PublishedResources.SpriteDraws);
        var uniform = graph.Published<GraphBuffer>(PublishedResources.SpriteView);
        var materialBuffer = graph.ImportBuffer(PublishedResources.Materials, Materials.Upload(_session));
        var tableBuf = _textures.Upload(_session);
        var tier = _session.Tier;

        var reads = new List<GraphAccess>
        {
            GraphAccess.Read(records, GraphBufferUsage.Storage),
            GraphAccess.Read(visible, GraphBufferUsage.Storage),
            GraphAccess.Read(uniform, GraphBufferUsage.Uniform),
            GraphAccess.Read(materialBuffer, GraphBufferUsage.Storage),
            GraphAccess.Read(draws, GraphBufferUsage.Indirect),
        };
        if (tier == CapabilityTier.T0) reads.Add(GraphAccess.Read(draws, GraphBufferUsage.Uniform));
        reads.AddRange(ImageTargets.ImageReads(graph, context.Id, SampledImages(view), _views.Views, _views.Targets.Images, _textures.HandleOf));

        graph.RasterPass(
            "sprites",
            new RasterPassDeclaration { Color = [color, id], Reads = reads },
            (pass, r) =>
            {
                for (var i = 0; i < _culling.Length; i++)
                {
                    if (_culling[i].Pipeline is null) return;
                }
                pass.SetBindGroup(1, _pages.GetBindGroup(tableBuf));
                pass.SetBindGroup(0, BindBuffers(r, _spritesLayout,
                    GpuBindGroupEntry.FromBuffer(0, r.Buffer(records)),
                    GpuBindGroupEntry.FromBuffer(1, r.Buffer(visible)),
                    GpuBindGroupEntry.FromBuffer(2, r.Buffer(uniform)),
                    GpuBindGroupEntry.FromBuffer(3, r.Buffer(materialBuffer))));
                if (tier != CapabilityTier.T0) pass.SetBindGroup(2, _emptyGroup);
                pass.SetBindGroup(3, _giRes.DummyGroup);

                var args = r.Buffer(draws);
                var basesOffset = BasesAt(segments.Length);
                for (var s = 0; s < drawn.Length; s++)
                {
                    var pipeline = drawn[s]?.Pipeline;
                    if (pipeline is null) continue;
                    pass.SetPipeline(pipeline);
                    if (tier == CapabilityTier.T0)
                    {
                        var offset = basesOffset + 256ul * (ulong)s;
                        pass.SetBindGroup(2, BindBuffers(r, _baseLayout, GpuBindGroupEntry.FromBuffer(0, args, offset, 4)));
                    }
                    r.DrawBucket(Materials.DrawBuckets[segments[s].Bucket]);
                    pass.DrawIndirect(args, 16ul * (ulong)s);
                }
            });

        graph.Publish(PublishedResources.SceneColor, color);
        graph.Publish(PublishedResources.SceneId, id);
    }

    public Task ReadyAsync() => _session.Pipelines.ReadyAsync();

    public void Dispose()
    {
        _cullPipelineLayout.Dispose();
        _cullLayout.Dispose();
        _drawLayout.Dispose();
        _spritesLayout.Dispose();
        _baseLayout.Dispose();
        _emptyGroup.Dispose();
        _emptyLayout.Dispose();
    }
}
