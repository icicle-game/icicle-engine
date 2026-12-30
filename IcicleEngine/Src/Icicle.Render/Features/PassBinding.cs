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

    /// <summary>What a bind group holds in <paramref name="slot"/> for this.</summary>
    /// <summary>This binding as slot <paramref name="slot"/> of a bind group the pass makes itself.</summary>
    public GpuBindGroupEntry Entry(IPassResources r, uint slot)
    {
        if (Sampler is { } sampler) return GpuBindGroupEntry.FromSampler(slot, sampler);
        var resource = Access!.Value.Resource;
        if (resource.Type == GraphResourceType.Buffer)
            return GpuBindGroupEntry.FromBuffer(slot, r.Buffer(new GraphBuffer(resource.Index)), 0, Size);
        var texture = r.Texture(new GraphTexture(resource.Index));
        return GpuBindGroupEntry.FromTextureView(slot, View is { } view ? r.TrackTransient(texture.CreateView(view)) : texture.CreateView());
    }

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
            if (bound.Sampler is not null || bound.Access is not null) entries.Add(bound.Entry(r, slot));
        }
        return r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = label,
            Layout = layout,
            Entries = entries,
        }));
    }
}
