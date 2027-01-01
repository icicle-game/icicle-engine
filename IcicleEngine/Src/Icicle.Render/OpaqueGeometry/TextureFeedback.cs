using Icicle.Gpu;
using Icicle.Render.Materials;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>
/// Notes which pages of the streamed Textures a View samples, for the <see cref="TextureStreamer"/>: at every 8th pixel each way
/// it runs the <c>surface</c> function of what is there with an <c>icicle_texture</c> library that marks the pages it looks
/// up. Only opaque surfaces are looked at; the Textures of all others are kept whole.
/// </summary>
internal sealed class TextureFeedback : IDisposable
{
    /// <summary>Pixels of the View along one side for each one looked at. The smallest page on the screen is about 64 across.</summary>
    public const int Step = 8;

    private const int OffsetAlignment = 256;
    private const int WorkgroupSize = 8;

    internal static readonly string Entry = $$"""
import icicle_draw::view;
import icicle_draw::triangle::{triangle_at, surface_input_of};
import icicle_instance_pool::Instance;
import icicle_material_table::header;
import icicle::frame::set_time;

struct Looked {
  bin: u32,
  // Pixels of the visibility buffer from one looked at to the next.
  step: u32,
  // Pixels of the View.
  size: vec2u,
}
{{DrawShaders.MovedTriangle}}
@group(0) @binding(1) var<uniform> looked: Looked;
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
@group(0) @binding(5) var<storage, read> visible: array<vec2u>;
@group(0) @binding(7) var vis_buffer: texture_2d<u32>;

@compute @workgroup_size({{WorkgroupSize}}, {{WorkgroupSize}}) fn mark(@builtin(global_invocation_id) id: vec3u) {
  let size = textureDimensions(vis_buffer);
  let px = id.xy * looked.step + looked.step / 2u;
  if (any(px >= size)) { return; }
  let vis = textureLoad(vis_buffer, px, 0).r;
  if (vis == 0u) { return; }
  let payload = vis - 1u;
  let entry = visible[payload >> 7u];
  let inst = instances[entry.x];
  let h = header(inst.material);
  if (h.shading_bin != looked.bin) { return; }
  @if(!icicle_deform) let seen = triangle_at(inst, entry.y, payload & 0x7fu, (vec2f(px) + 0.5) / vec2f(size), vec2f(looked.size));@if(icicle_deform) let seen = moved_triangle_at(entry.x, inst, entry.y, payload & 0x7fu, (vec2f(px) + 0.5) / vec2f(size), vec2f(looked.size));
  set_time(view.frame.x);@if(icicle_eye) icicle::shading::set_eye(view.camera.xyz);
  _ = model::surface(params::load(h.params), surface_input_of(seen, inst, entry.x));
}
""";

    private readonly GpuSession _session;
    private readonly TexturePages _pages;
    private readonly TextureTable _textures;
    private readonly MaterialTable _materials;
    private readonly Func<ShadingBinSpec, ShaderSource> _link;
    private readonly IGpuBindGroupLayout _layout;
    private readonly IGpuPipelineLayout _pipelineLayout;
    private readonly Dictionary<string, CachedPipeline<IGpuComputePipeline>> _pipelines = new(StringComparer.Ordinal);

    public TextureFeedback(GpuSession session, TexturePages pages, TextureTable textures, MaterialTable materials, Func<ShadingBinSpec, ShaderSource> link)
    {
        (_session, _pages, _textures, _materials, _link) = (session, pages, textures, materials, link);
        var read = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage };
        _layout = session.Device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.textureFeedback",
            Entries =
            [
                Entry(0, new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform }),
                Entry(1, new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform, HasDynamicOffset = true }),
                Entry(2, read),
                Entry(3, read),
                Entry(4, read),
                Entry(5, read),
                Entry(TexturePages.WantedBinding, new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage }),
                new GpuBindGroupLayoutEntry
                {
                    Binding = 7,
                    Visibility = GpuShaderStage.Compute,
                    Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Uint },
                },
            ],
        });
        _pipelineLayout = session.Device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_layout, pages.Layout] });

        static GpuBindGroupLayoutEntry Entry(uint binding, GpuBufferBindingLayout buffer) =>
            new() { Binding = binding, Visibility = GpuShaderStage.Compute, Buffer = buffer };
    }

    /// <summary>
    /// The buffer to note into if the streamer asks the View for it this frame. Null too while pipelines for it still compile:
    /// what a missing one samples would count as not sampled.
    /// </summary>
    public IGpuBuffer? BufferFor(string view)
    {
        if (!_pages.Streamer.Asks) return null;
        var ready = true;
        foreach (var bin in _materials.ShadingBins) ready &= PipelineOf(bin).Status != PipelineStatus.Pending;
        return ready ? _pages.Streamer.FeedbackOf(view, _textures) : null;
    }

    /// <summary>Notes into <paramref name="wanted"/> from a visibility buffer that has a pixel for each of the View, or for each <see cref="Step"/>th.</summary>
    public void Setup(IGraphBuilder graph, IGpuBuffer wanted, GraphTexture visBuffer, (uint Width, uint Height) size, bool everyPixel)
    {
        var bins = _materials.ShadingBins.ToArray();
        const int strideWords = OffsetAlignment / 4;
        var words = new uint[strideWords * bins.Length];
        for (var b = 0; b < bins.Length; b++)
        {
            ReadOnlySpan<uint> looked = [(uint)b, everyPixel ? (uint)Step : 1u, size.Width, size.Height];
            looked.CopyTo(words.AsSpan(strideWords * b));
        }
        var uniforms = graph.UploadBuffer("icicle.textureFeedbackBins", words.AsSpan());
        var into = graph.ImportBuffer("icicle.textureFeedback", wanted);
        graph.Output(into);
        var view = graph.Published<GraphBuffer>(PublishedResources.View);
        var geometry = graph.Published<GraphBuffer>(PublishedResources.GeometryPool);
        var instances = graph.Published<GraphBuffer>(PublishedResources.InstancePool);
        var materials = graph.Published<GraphBuffer>(PublishedResources.Materials);
        var visible = graph.Published<GraphBuffer>(PublishedResources.VisibleClusters);
        var table = graph.Published<GraphBuffer>(PublishedResources.TexturePages);
        graph.ComputePass(
            "textureFeedback",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(view, GraphBufferUsage.Uniform),
                    GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(geometry, GraphBufferUsage.Storage),
                    GraphAccess.Read(instances, GraphBufferUsage.Storage),
                    GraphAccess.Read(materials, GraphBufferUsage.Storage),
                    GraphAccess.Read(visible, GraphBufferUsage.Storage),
                    GraphAccess.Read(table, GraphBufferUsage.Storage),
                    GraphAccess.Read(visBuffer, GraphTextureUsage.Sampled),
                ],
                Writes = [GraphAccess.Write(into, GraphBufferUsage.Storage)],
            },
            (pass, r) =>
            {
                var group = r.TrackTransient(_session.Device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = _layout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(view)),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(uniforms), 0, 16),
                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(geometry)),
                        GpuBindGroupEntry.FromBuffer(3, r.Buffer(instances)),
                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(materials)),
                        GpuBindGroupEntry.FromBuffer(5, r.Buffer(visible)),
                        GpuBindGroupEntry.FromBuffer(TexturePages.WantedBinding, r.Buffer(into)),
                        GpuBindGroupEntry.FromTextureView(7, r.Texture(visBuffer).CreateView()),
                    ],
                }));
                pass.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(table)));
                Span<uint> offset = stackalloc uint[1];
                for (var b = 0; b < bins.Length; b++)
                {
                    if (PipelineOf(bins[b]).Pipeline is not { } pipeline) continue;
                    offset[0] = (uint)(OffsetAlignment * b);
                    pass.SetPipeline(pipeline);
                    pass.SetBindGroup(0, group, offset);
                    pass.DispatchWorkgroups(Groups(size.Width), Groups(size.Height));
                }
            });

        static uint Groups(uint pixels) => (pixels + Step * WorkgroupSize - 1) / (Step * WorkgroupSize);
    }

    private CachedPipeline<IGpuComputePipeline> PipelineOf(ShadingBinSpec bin)
    {
        if (_pipelines.TryGetValue(bin.Key, out var cached)) return cached;
        return _pipelines[bin.Key] = _session.Pipelines.Compute(
            $"icicle.textureFeedback/{bin.Key}/{_session.Tier}",
            new ComputePipelineRequest(
                () => _link(bin),
                new ComputePipelineState
                {
                    Label = $"icicle.textureFeedback/{bin.Key}",
                    Layout = _pipelineLayout,
                    Compute = new ComputeStageState { EntryPoint = "mark" },
                }));
    }

    public void Dispose()
    {
        _pipelineLayout.Dispose();
        _layout.Dispose();
    }
}
