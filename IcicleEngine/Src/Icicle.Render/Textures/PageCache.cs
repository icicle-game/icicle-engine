using Icicle.Gpu;

namespace Icicle.Render.Textures;

/// <summary>
/// A <c>texture_2d_array</c> of square slots, one <see cref="TexturePage"/> each, that sRGB and linear Textures share: the two
/// formats differ only in how the same bytes are read. The lowest free slot is taken first, and layers are added as slots run out.
/// </summary>
internal sealed class PageCache(GpuSession session, string label, GpuTextureFormat srgb, GpuTextureFormat linear, int across) : IDisposable
{
    private readonly PriorityQueue<int, int> _free = new();
    private int _untouched;

    public GpuTextureFormat Srgb { get; } = srgb;
    public GpuTextureFormat Linear { get; } = linear;
    public IGpuTexture? Texture { get; private set; }
    public int Layers { get; private set; }
    public int Used { get; private set; }
    public int SlotsPerLayer => across * across;
    public int Capacity => Layers * SlotsPerLayer;
    public ulong SlotBytes => (ulong)BlockTextureBytes(PagedTexture.SlotSize);

    /// <summary>Texels along one side of a layer.</summary>
    public int LayerSize => across * PagedTexture.SlotSize;

    public GpuTextureFormat FormatOf(TextureColorSpace space) => space == TextureColorSpace.Srgb ? Srgb : Linear;

    public int Take()
    {
        if (!_free.TryDequeue(out var slot, out _))
        {
            if (_untouched == Capacity) throw new InvalidOperationException("The page cache has no free slot.");
            slot = _untouched++;
        }
        Used++;
        return slot;
    }

    public void Give(int slot)
    {
        _free.Enqueue(slot, slot);
        Used--;
    }

    /// <summary>What the page table holds for a page of <paramref name="level"/> in <paramref name="slot"/>: column, row, level, layer.</summary>
    public uint WordOf(int slot, int level)
    {
        var (layer, inLayer) = Math.DivRem(slot, SlotsPerLayer);
        var (row, column) = Math.DivRem(inLayer, across);
        return (uint)(column | (row << 5) | (level << 10) | (layer << 14));
    }

    /// <summary>Fills the slot from <paramref name="pixels"/>: a slot of them, or a larger image whose rows are <paramref name="bytesPerRow"/> apart, from <paramref name="offset"/> on.</summary>
    public void Write(int slot, ReadOnlySpan<byte> pixels, int offset = 0, int? bytesPerRow = null)
    {
        var (layer, inLayer) = Math.DivRem(slot, SlotsPerLayer);
        var (row, column) = Math.DivRem(inLayer, across);
        var (_, blockHeight, _) = Srgb.BlockFootprint();
        session.Device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo
            {
                Texture = Texture!,
                Origin = new GpuOrigin3D((uint)(column * PagedTexture.SlotSize), (uint)(row * PagedTexture.SlotSize), (uint)layer),
            },
            pixels,
            new GpuTexelCopyBufferLayout
            {
                Offset = (ulong)offset,
                BytesPerRow = (uint)(bytesPerRow ?? pixels.Length * (int)blockHeight / PagedTexture.SlotSize),
                RowsPerImage = PagedTexture.SlotSize / blockHeight,
            },
            new GpuExtent3D(PagedTexture.SlotSize, PagedTexture.SlotSize, 1));
    }

    /// <summary>Makes the texture <paramref name="layers"/> layers deep and carries over what it holds.</summary>
    public void Grow(int layers)
    {
        var size = (uint)LayerSize;
        var texture = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = label,
            Format = Srgb,
            ViewFormats = [Srgb, Linear],
            Size = new GpuExtent3D(size, size, (uint)layers),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        });
        if (Texture is { } old)
        {
            using var encoder = session.Device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = $"{label}.grow" });
            encoder.CopyTextureToTexture(
                new GpuTexelCopyTextureInfo { Texture = old },
                new GpuTexelCopyTextureInfo { Texture = texture },
                new GpuExtent3D(size, size, (uint)Layers));
            using var commands = encoder.Finish();
            session.Device.Queue.Submit([commands]);
            old.Destroy();
            old.Dispose();
        }
        Texture = texture;
        Layers = layers;
    }

    public void Dispose()
    {
        Texture?.Destroy();
        Texture?.Dispose();
        Texture = null;
    }

    private int BlockTextureBytes(int side)
    {
        var (blockWidth, blockHeight, blockBytes) = Srgb.BlockFootprint();
        return (int)(side / blockWidth * (side / blockHeight) * blockBytes);
    }
}
