using Icicle.Gpu;
using Icicle.Render.Extract;

namespace Icicle.Render.OpaqueGeometry;

/// <summary><c>@group(2)</c> bind group carrying the Reversed-Z shadow map array (Layer 0 sun, Layer 1 local atlas), comparison sampler, dynamic lights, and local shadow uniforms.</summary>
public sealed class SunShadow : IDisposable
{
    public const int MaxLocalShadowTiles = LightingComponents.MaxLocalShadowTiles;
    public const int LocalShadowTileBytes = 80;
    public const int LocalShadowUniformBytes = 16 + MaxLocalShadowTiles * LocalShadowTileBytes;

    private static readonly byte[] EmptyLocalShadowsBuffer = new byte[LocalShadowUniformBytes];

    private sealed class Fallbacks(IGpuBuffer lights, IGpuBuffer localShadows) : IDisposable
    {
        public IGpuBuffer Lights { get; } = lights;
        public IGpuBuffer LocalShadows { get; } = localShadows;

        public void Dispose()
        {
            Lights.Destroy();
            Lights.Dispose();
            LocalShadows.Destroy();
            LocalShadows.Dispose();
        }
    }

    private readonly IGpuDevice _device;
    private readonly IGpuSampler _sampler;
    private readonly IGpuBuffer _fallbackLights;
    private readonly IGpuBuffer _fallbackLocalShadows;

    public IGpuBindGroupLayout Layout { get; }
    public IGpuBuffer FallbackLocalShadows => _fallbackLocalShadows;

    public SunShadow(GpuSession session, string label, GpuShaderStage visibility)
    {
        _device = session.Device;
        _sampler = CreateShadowSampler(session);
        var fallbacks = session.Shared(static s =>
        {
            var lights = s.CreateBuffer(new GpuBufferDescriptor
            {
                Label = "icicle.lights.dummy",
                Size = (ulong)SceneLightingResources.EmptyLightsBuffer.Length,
                Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
            });
            s.Device.Queue.WriteBuffer(lights, 0, SceneLightingResources.EmptyLightsBuffer);
            var localShadows = s.CreateBuffer(new GpuBufferDescriptor
            {
                Label = "icicle.localShadows.dummy",
                Size = LocalShadowUniformBytes,
                Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
            });
            s.Device.Queue.WriteBuffer(localShadows, 0, EmptyLocalShadowsBuffer);
            return new Fallbacks(lights, localShadows);
        });
        _fallbackLights = fallbacks.Lights;
        _fallbackLocalShadows = fallbacks.LocalShadows;
        Layout = _device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = label,
            Entries =
            [
                new() { Binding = 0, Visibility = visibility, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth, ViewDimension = GpuTextureViewDimension.D2Array } },
                new() { Binding = 1, Visibility = visibility, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Comparison } },
                new() { Binding = 2, Visibility = visibility, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 3, Visibility = visibility, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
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
        GraphBuffer? lights = null,
        GraphBuffer? localShadows = null) =>
        resources.TrackTransient(_device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Layout = Layout,
            Entries =
            [
                GpuBindGroupEntry.FromTextureView(0, resources.TrackTransient(resources.Texture(shadowMap).CreateView(new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array }))),
                GpuBindGroupEntry.FromSampler(1, _sampler),
                GpuBindGroupEntry.FromBuffer(2, lights is { } lb ? resources.Buffer(lb) : _fallbackLights),
                GpuBindGroupEntry.FromBuffer(3, localShadows is { } ls ? resources.Buffer(ls) : _fallbackLocalShadows),
            ],
        }));

    public void Dispose()
    {
        _sampler.Dispose();
        Layout.Dispose();
    }
}
