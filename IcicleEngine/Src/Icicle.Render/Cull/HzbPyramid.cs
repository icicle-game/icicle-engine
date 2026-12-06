using System.Numerics;
using Icicle.Gpu;
using Icicle.Render.Shaders;

namespace Icicle.Render.Cull;

public readonly record struct HzbDimensions(uint Width, uint Height, uint MipLevelCount);

/// <summary>Builds conservative Reversed-Z (<c>min()</c>) <c>r32float</c> HZB depth pyramids in one compute pass.</summary>
public sealed class HzbBuilder : IDisposable
{
    private const string Mip0Shader = """
@group(0) @binding(0) var src_depth: texture_depth_2d;
@group(0) @binding(1) var dst_hzb: texture_storage_2d<r32float, write>;

@compute @workgroup_size(8, 8)
fn build_mip0(@builtin(global_invocation_id) id: vec3u) {
  let dst_size = textureDimensions(dst_hzb);
  if (id.x >= dst_size.x || id.y >= dst_size.y) { return; }
  let src_size = textureDimensions(src_depth);
  let x0 = (id.x * src_size.x) / dst_size.x;
  let x1 = min(src_size.x, ((id.x + 1u) * src_size.x + dst_size.x - 1u) / dst_size.x);
  let y0 = (id.y * src_size.y) / dst_size.y;
  let y1 = min(src_size.y, ((id.y + 1u) * src_size.y + dst_size.y - 1u) / dst_size.y);
  var d = 1.0;
  for (var sy = y0; sy < y1; sy++) {
    for (var sx = x0; sx < x1; sx++) {
      d = min(d, textureLoad(src_depth, vec2u(sx, sy), 0));
    }
  }
  textureStore(dst_hzb, id.xy, vec4f(d, 0.0, 0.0, 0.0));
}
""";

    private const string ReduceShader = """
@group(0) @binding(0) var src_hzb: texture_2d<f32>;
@group(0) @binding(1) var dst_hzb: texture_storage_2d<r32float, write>;

@compute @workgroup_size(8, 8)
fn reduce_mip(@builtin(global_invocation_id) id: vec3u) {
  let dst_size = textureDimensions(dst_hzb);
  if (id.x >= dst_size.x || id.y >= dst_size.y) { return; }
  let src_size = textureDimensions(src_hzb, 0);
  let x0 = min(id.x * 2u, src_size.x - 1u);
  let x1 = min(id.x * 2u + 1u, src_size.x - 1u);
  let y0 = min(id.y * 2u, src_size.y - 1u);
  let y1 = min(id.y * 2u + 1u, src_size.y - 1u);
  let d00 = textureLoad(src_hzb, vec2u(x0, y0), 0).r;
  let d10 = textureLoad(src_hzb, vec2u(x1, y0), 0).r;
  let d01 = textureLoad(src_hzb, vec2u(x0, y1), 0).r;
  let d11 = textureLoad(src_hzb, vec2u(x1, y1), 0).r;
  textureStore(dst_hzb, id.xy, vec4f(min(min(d00, d10), min(d01, d11)), 0.0, 0.0, 0.0));
}
""";

    private sealed class HzbEntry(IGpuTextureView mip0View, IGpuBindGroup[] reduceGroups) : IDisposable
    {
        public readonly IGpuTextureView Mip0View = mip0View;
        public readonly Dictionary<IGpuTexture, Mip0Group> Mip0Groups = new(ReferenceEqualityComparer.Instance);
        public readonly IGpuBindGroup[] ReduceGroups = reduceGroups;

        public void Dispose()
        {
            foreach (var g in Mip0Groups.Values) g.Dispose();
            foreach (var g in ReduceGroups) g.Dispose();
            Mip0View.Dispose();
        }
    }

    private sealed record Mip0Group(IGpuTextureView DepthView, IGpuBindGroup Group) : IDisposable
    {
        public void Dispose()
        {
            Group.Dispose();
            DepthView.Dispose();
        }
    }

    private readonly GpuSession _session;
    private readonly IGpuBindGroupLayout _mip0Layout;
    private readonly IGpuBindGroupLayout _reduceLayout;
    private readonly IGpuPipelineLayout _mip0PipelineLayout;
    private readonly IGpuPipelineLayout _reducePipelineLayout;
    private readonly CachedPipeline<IGpuComputePipeline> _mip0Pipeline;
    private readonly CachedPipeline<IGpuComputePipeline> _reducePipeline;
    private readonly Dictionary<IGpuTexture, HzbEntry> _hzbCache = new(ReferenceEqualityComparer.Instance);

    public static HzbDimensions ComputeDimensions(uint width, uint height)
    {
        static uint PrevPow2(uint n)
        {
            var v = Math.Max(1u, n);
            return 1u << BitOperations.Log2(v);
        }
        var w = PrevPow2(width);
        var h = PrevPow2(height);
        var mips = (uint)(BitOperations.Log2(Math.Max(w, h)) + 1);
        return new HzbDimensions(w, h, mips);
    }

    private static readonly ShaderLibrary HzbLibrary = new(
        "icicle_hzb",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./mip0.wesl"] = Mip0Shader,
            ["./reduce.wesl"] = ReduceShader,
        });

    public HzbBuilder(GpuSession session)
    {
        _session = session;
        var device = session.Device;
        var tier = session.Tier;
        _mip0Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.hzb.mip0",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, StorageTexture = new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.R32Float } },
            ],
        });
        _reduceLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.hzb.reduce",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.UnfilterableFloat } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, StorageTexture = new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.R32Float } },
            ],
        });

        _mip0PipelineLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_mip0Layout] });
        _reducePipelineLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_reduceLayout] });

        var libs = new ShaderLibraries();
        libs.Add(HzbLibrary);

        _mip0Pipeline = session.Pipelines.Compute(
            $"icicle.hzb.mip0/{tier}",
            new ComputePipelineRequest(
                () => libs.Link("icicle_hzb::mip0", tier, device.Features),
                new ComputePipelineState
                {
                    Label = "icicle.hzb.mip0",
                    Layout = _mip0PipelineLayout,
                    Compute = new ComputeStageState { EntryPoint = "build_mip0" },
                }));
        _reducePipeline = session.Pipelines.Compute(
            $"icicle.hzb.reduce/{tier}",
            new ComputePipelineRequest(
                () => libs.Link("icicle_hzb::reduce", tier, device.Features),
                new ComputePipelineState
                {
                    Label = "icicle.hzb.reduce",
                    Layout = _reducePipelineLayout,
                    Compute = new ComputeStageState { EntryPoint = "reduce_mip" },
                }));
    }

    public void Encode(IGpuComputePassEncoder pass, IGpuTexture srcDepth, IGpuTexture dstHzb)
    {
        if (_mip0Pipeline.Pipeline is null || _reducePipeline.Pipeline is null) return;
        var w0 = dstHzb.Width;
        var h0 = dstHzb.Height;
        if (!_hzbCache.TryGetValue(dstHzb, out var cached))
        {
            DropDestroyed();
            cached = BuildEntry(dstHzb);
            _hzbCache.Add(dstHzb, cached);
        }
        if (!cached.Mip0Groups.TryGetValue(srcDepth, out var mip0Group))
        {
            DropDestroyed();
            var depthView = srcDepth.CreateView(new GpuTextureViewDescriptor { BaseMipLevel = 0, MipLevelCount = 1 });
            mip0Group = new Mip0Group(depthView, _session.Device.CreateBindGroup(new GpuBindGroupDescriptor
            {
                Layout = _mip0Layout,
                Entries =
                [
                    GpuBindGroupEntry.FromTextureView(0, depthView),
                    GpuBindGroupEntry.FromTextureView(1, cached.Mip0View),
                ],
            }));
            cached.Mip0Groups.Add(srcDepth, mip0Group);
        }

        pass.SetPipeline(_mip0Pipeline.Pipeline);
        pass.SetBindGroup(0, mip0Group.Group);
        pass.DispatchWorkgroups((w0 + 7u) / 8u, (h0 + 7u) / 8u);

        if (cached.ReduceGroups.Length == 0) return;
        pass.SetPipeline(_reducePipeline.Pipeline);
        for (var i = 0; i < cached.ReduceGroups.Length; i++)
        {
            var m = i + 1;
            var mw = Math.Max(1u, w0 >> m);
            var mh = Math.Max(1u, h0 >> m);
            pass.SetBindGroup(0, cached.ReduceGroups[i]);
            pass.DispatchWorkgroups((mw + 7u) / 8u, (mh + 7u) / 8u);
        }
    }

    // Graph-pooled textures are destroyed on resize; their views and bind groups would otherwise stay alive (on Web, forever).
    private void DropDestroyed()
    {
        foreach (var (dst, entry) in _hzbCache)
        {
            if (!_session.IsLive(dst))
            {
                entry.Dispose();
                _hzbCache.Remove(dst);
                continue;
            }
            foreach (var (src, group) in entry.Mip0Groups)
            {
                if (_session.IsLive(src)) continue;
                group.Dispose();
                entry.Mip0Groups.Remove(src);
            }
        }
    }

    private HzbEntry BuildEntry(IGpuTexture dstHzb)
    {
        var mips = dstHzb.MipLevelCount;
        var mip0View = dstHzb.CreateView(new GpuTextureViewDescriptor { BaseMipLevel = 0, MipLevelCount = 1 });
        var groups = new IGpuBindGroup[Math.Max(0, (int)mips - 1)];
        var prev = mip0View;
        for (uint m = 1; m < mips; m++)
        {
            var next = dstHzb.CreateView(new GpuTextureViewDescriptor { BaseMipLevel = m, MipLevelCount = 1 });
            groups[m - 1] = _session.Device.CreateBindGroup(new GpuBindGroupDescriptor
            {
                Layout = _reduceLayout,
                Entries =
                [
                    GpuBindGroupEntry.FromTextureView(0, prev),
                    GpuBindGroupEntry.FromTextureView(1, next),
                ],
            });
            if (!ReferenceEquals(prev, mip0View))
                prev.Dispose();
            prev = next;
        }
        if (!ReferenceEquals(prev, mip0View))
            prev.Dispose();
        return new HzbEntry(mip0View, groups);
    }

    public Task ReadyAsync() => _session.Pipelines.ReadyAsync();

    public void Dispose()
    {
        foreach (var entry in _hzbCache.Values) entry.Dispose();
        _hzbCache.Clear();
        _mip0PipelineLayout.Dispose();
        _reducePipelineLayout.Dispose();
        _mip0Layout.Dispose();
        _reduceLayout.Dispose();
    }
}
