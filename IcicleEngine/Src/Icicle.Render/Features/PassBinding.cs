using Icicle.Gpu;

namespace Icicle.Render.Features;

/// <summary>What one slot of a pass's <c>@group(0)</c> holds: a graph resource the pass reads or writes, or a sampler.</summary>
public readonly struct PassBinding
{
    public GraphAccess? Access { get; }
    public IGpuSampler? Sampler { get; }
    /// <summary>How the shader sees a texture; its default view when omitted.</summary>
    public GpuTextureViewDescriptor? View { get; init; }
    /// <summary>How many bytes of a buffer the shader sees; all of them when omitted.</summary>
    public ulong? Size { get; init; }

    public PassBinding(GraphAccess access) => Access = access;
    public PassBinding(IGpuSampler sampler) => Sampler = sampler;

    public static implicit operator PassBinding(GraphAccess access) => new(access);
    public static PassBinding Of(IGpuSampler sampler) => new(sampler);

    /// <summary>The bind group for <paramref name="bindings"/>, which lives until the frame is submitted.</summary>
    internal static IGpuBindGroup Group(
        IPassResources r,
        string label,
        IGpuBindGroupLayout layout,
        IReadOnlyDictionary<uint, PassBinding> bindings)
    {
        var entries = new List<GpuBindGroupEntry>(bindings.Count);
        foreach (var (slot, bound) in bindings)
        {
            if (bound.Sampler is { } sampler)
            {
                entries.Add(GpuBindGroupEntry.FromSampler(slot, sampler));
            }
            else if (bound.Access is { Resource: var resource })
            {
                if (resource.Type == GraphResourceType.Buffer)
                {
                    entries.Add(GpuBindGroupEntry.FromBuffer(slot, r.Buffer(new GraphBuffer(resource.Index)), 0, bound.Size));
                    continue;
                }
                var texture = r.Texture(new GraphTexture(resource.Index));
                entries.Add(GpuBindGroupEntry.FromTextureView(
                    slot,
                    bound.View is { } view ? r.TrackTransient(texture.CreateView(view)) : texture.CreateView()));
            }
        }
        return r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = label,
            Layout = layout,
            Entries = entries,
        }));
    }
}
