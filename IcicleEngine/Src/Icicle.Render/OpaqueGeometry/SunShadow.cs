using Icicle.Gpu;
using Icicle.Render.Decals;
using Icicle.Render.Extract;

namespace Icicle.Render.OpaqueGeometry;

/// <summary><c>@group(2)</c> bind group carrying the Reversed-Z shadow map array (the squares of the sun from the finest on, then the local atlas), comparison sampler, dynamic lights, local shadow uniforms, a sampler that reads the map as it is, the Decals of the View, and where in the map its <see cref="SunPages"/> are.</summary>
public sealed class SunShadow : IDisposable
{
    private static readonly SharedKey<IGpuBuffer> FallbackLightsKey = new(static s =>
    {
        var lights = s.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.lights.dummy",
            Size = (ulong)SceneLightingResources.EmptyLightsBuffer.Length,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
        });
        s.Device.Queue.WriteBuffer(lights, 0, SceneLightingResources.EmptyLightsBuffer);
        return lights;
    });

    /// <summary>For a View without <see cref="SunPages"/>.</summary>
    private static readonly SharedKey<IGpuTexture> NoPagesKey = new(static session => session.CreateTexture(new GpuTextureDescriptor
    {
        Label = "icicle.shadowPages.none",
        Format = GpuTextureFormat.R32Uint,
        Size = new GpuExtent3D(1, 1, 1),
        Usage = GpuTextureUsage.TextureBinding,
    }));

    /// <summary>What shaders that look the sun's shadow up bind as the table of its pages.</summary>
    public static GraphTexture PagesOf(IGraphBuilder graph, GpuSession session) =>
        graph.TryPublished<GraphTexture>(PublishedResources.ShadowPages) ?? graph.ImportTexture("icicle.shadowPages.none", session.Shared(NoPagesKey));

    private readonly IGpuDevice _device;
    private readonly IGpuSampler _sampler;
    private readonly IGpuSampler _nearest;
    private readonly IGpuBuffer _fallbackLights;
    private readonly IGpuBuffer _fallbackLocalShadows;
    private readonly IGpuBuffer _noDecals;

    public IGpuBindGroupLayout Layout { get; }
    public IGpuBuffer FallbackLocalShadows => _fallbackLocalShadows;

    public SunShadow(GpuSession session, string label, GpuShaderStage visibility)
    {
        _device = session.Device;
        _sampler = CreateShadowSampler(session);
        _nearest = _device.CreateSampler(new GpuSamplerDescriptor { Label = "icicle.shadowNearest" });
        _fallbackLights = session.Shared(FallbackLightsKey);
        _fallbackLocalShadows = LocalShadowAtlas.EmptyUniforms(session);
        _noDecals = DecalTiles.None(session);
        Layout = _device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = label,
            Entries =
            [
                new() { Binding = 0, Visibility = visibility, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth, ViewDimension = GpuTextureViewDimension.D2Array } },
                new() { Binding = 1, Visibility = visibility, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Comparison } },
                new() { Binding = 2, Visibility = visibility, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 3, Visibility = visibility, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 4, Visibility = visibility, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.NonFiltering } },
                new() { Binding = 5, Visibility = visibility, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 6, Visibility = visibility, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Uint } },
            ],
        });
    }

    public static IGpuSampler CreateShadowSampler(GpuSession session) =>
        session.Device.CreateSampler(new GpuSamplerDescriptor
        {
            Label = "icicle.shadowSampler",
            Compare = GpuCompareFunction.GreaterEqual,
            MagFilter = GpuFilterMode.Linear,
            MinFilter = GpuFilterMode.Linear,
        });

    public IGpuBindGroup CreateBindGroup(
        IPassResources resources,
        GraphTexture shadowMap,
        GraphTexture pages,
        GraphBuffer? lights = null,
        GraphBuffer? localShadows = null,
        GraphBuffer? decals = null) =>
        resources.TrackTransient(_device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Layout = Layout,
            Entries =
            [
                GpuBindGroupEntry.FromTextureView(0, resources.TrackTransient(resources.Texture(shadowMap).CreateView(new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array }))),
                GpuBindGroupEntry.FromSampler(1, _sampler),
                GpuBindGroupEntry.FromBuffer(2, lights is { } lb ? resources.Buffer(lb) : _fallbackLights),
                GpuBindGroupEntry.FromBuffer(3, localShadows is { } ls ? resources.Buffer(ls) : _fallbackLocalShadows),
                GpuBindGroupEntry.FromSampler(4, _nearest),
                GpuBindGroupEntry.FromBuffer(5, decals is { } d ? resources.Buffer(d) : _noDecals),
                GpuBindGroupEntry.FromTextureView(6, resources.Texture(pages).CreateView()),
            ],
        }));

    public void Dispose()
    {
        _sampler.Dispose();
        _nearest.Dispose();
        Layout.Dispose();
    }
}
