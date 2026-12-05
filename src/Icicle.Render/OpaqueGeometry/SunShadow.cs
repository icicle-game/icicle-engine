using System.Runtime.CompilerServices;
using Icicle.Gpu;
using Icicle.Render.Extract;

namespace Icicle.Render.OpaqueGeometry;

/// <summary><c>@group(2)</c> bind group carrying the directional Reversed-Z shadow map, comparison sampler, and dynamic lights buffer.</summary>
public sealed class SunShadow : IDisposable
{
    private static readonly ConditionalWeakTable<GpuSession, IGpuBuffer> DummyLights = new();

    private readonly IGpuDevice _device;
    private readonly IGpuSampler _sampler;
    private readonly IGpuBuffer _fallbackLights;

    public IGpuBindGroupLayout Layout { get; }

    public SunShadow(GpuSession session, string label, GpuShaderStage visibility)
    {
        _device = session.Device;
        _sampler = CreateShadowSampler(session);
        _fallbackLights = DummyLights.GetValue(session, static s =>
        {
            var buf = s.CreateBuffer(new GpuBufferDescriptor
            {
                Label = "icicle.lights.dummy",
                Size = (ulong)SceneLightingResources.EmptyLightsBuffer.Length,
                Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
            });
            s.Device.Queue.WriteBuffer(buf, 0, SceneLightingResources.EmptyLightsBuffer);
            return buf;
        });
        Layout = _device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = label,
            Entries =
            [
                new() { Binding = 0, Visibility = visibility, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth, ViewDimension = GpuTextureViewDimension.D2Array } },
                new() { Binding = 1, Visibility = visibility, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Comparison } },
                new() { Binding = 2, Visibility = visibility, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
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

    public IGpuBindGroup CreateBindGroup(IPassResources resources, GraphTexture shadowMap, GraphBuffer? lights = null) =>
        resources.TrackTransient(_device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Layout = Layout,
            Entries =
            [
                GpuBindGroupEntry.FromTextureView(0, resources.TrackTransient(resources.Texture(shadowMap).CreateView(new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array }))),
                GpuBindGroupEntry.FromSampler(1, _sampler),
                GpuBindGroupEntry.FromBuffer(2, lights is { } lb ? resources.Buffer(lb) : _fallbackLights),
            ],
        }));

    public void Dispose()
    {
        _sampler.Dispose();
        Layout.Dispose();
    }
}
