using Icicle.Gpu;

namespace Icicle.Render.Textures;

/// <summary>
/// A <c>texture_2d_array</c> of square slots, one <see cref="TexturePage"/> each, that sRGB and linear Textures share: the two
/// formats differ only in how the same bytes are read. A slot holds its page and, in the second mip level, the same part of the
/// Texture one level coarser, so that a shader blends the two in one look. The lowest free slot is taken first, and layers are
/// added as slots run out.
/// </summary>
internal sealed class PageCache(GpuSession session, string label, GpuTextureFormat srgb, GpuTextureFormat linear, int across) : IDisposable
{
    private readonly PriorityQueue<int, int> _free = new();
    private int _untouched;
    private IGpuCommandEncoder? _copies;

    public GpuTextureFormat Srgb { get; } = srgb;
    public GpuTextureFormat Linear { get; } = linear;
    public IGpuTexture? Texture { get; private set; }
    public int Layers { get; private set; }
    public int Used { get; private set; }
    public int SlotsPerLayer => across * across;
    public int Capacity => Layers * SlotsPerLayer;
    public ulong SlotBytes => (ulong)(BlockTextureBytes(PagedTexture.SlotSize) + BlockTextureBytes(PagedTexture.SlotSize / 2));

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

    /// <summary>
    /// Fills a mip level of the slot from <paramref name="pixels"/>: just those, or a larger image whose rows are
    /// <paramref name="bytesPerRow"/> apart, from <paramref name="offset"/> on.
    /// </summary>
    public void Write(int slot, ReadOnlySpan<byte> pixels, int offset = 0, int? bytesPerRow = null, int level = 0)
    {
        var side = PagedTexture.SlotSize >> level;
        var (layer, inLayer) = Math.DivRem(slot, SlotsPerLayer);
        var (row, column) = Math.DivRem(inLayer, across);
        var (_, blockHeight, _) = Srgb.BlockFootprint();
        session.Device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo
            {
                Texture = Texture!,
                MipLevel = (uint)level,
                Origin = new GpuOrigin3D((uint)(column * side), (uint)(row * side), (uint)layer),
            },
            pixels,
            new GpuTexelCopyBufferLayout
            {
                Offset = (ulong)offset,
                BytesPerRow = (uint)(bytesPerRow ?? pixels.Length * (int)blockHeight / side),
                RowsPerImage = (uint)side / blockHeight,
            },
            new GpuExtent3D((uint)side, (uint)side, 1));
    }

    /// <summary>
    /// Gives <paramref name="slot"/> its second mip level: a quarter of the page in <paramref name="coarser"/>, the left or right and
    /// upper or lower one, with half a border. It is there after <see cref="Submit"/>.
    /// </summary>
    public void CopyNextLevel(int coarser, int right, int down, int slot)
    {
        const int side = PagedTexture.SlotSize / 2;
        const int border = PagedTexture.Border / 2;
        _copies ??= session.Device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = $"{label}.nextLevels" });
        _copies.CopyTextureToTexture(
            At(coarser, PagedTexture.SlotSize, 0, border + right * PagedTexture.PageSize / 2, border + down * PagedTexture.PageSize / 2),
            At(slot, side, 1, 0, 0),
            new GpuExtent3D(side, side, 1));

        GpuTexelCopyTextureInfo At(int slot, int size, uint level, int x, int y)
        {
            var (layer, inLayer) = Math.DivRem(slot, SlotsPerLayer);
            var (row, column) = Math.DivRem(inLayer, across);
            return new GpuTexelCopyTextureInfo { Texture = Texture!, MipLevel = level, Origin = new GpuOrigin3D((uint)(column * size + x), (uint)(row * size + y), (uint)layer) };
        }
    }

    /// <summary>Has the copies made that are due.</summary>
    public void Submit()
    {
        if (_copies is not { } encoder) return;
        _copies = null;
        using (encoder)
        {
            using var commands = encoder.Finish();
            session.Device.Queue.Submit([commands]);
        }
    }

    /// <summary>Makes the texture <paramref name="layers"/> layers deep and carries over what it holds.</summary>
    public void Grow(int layers)
    {
        Submit();
        var size = (uint)LayerSize;
        var texture = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = label,
            Format = Srgb,
            ViewFormats = [Srgb, Linear],
            Size = new GpuExtent3D(size, size, (uint)layers),
            MipLevelCount = 2,
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        });
        if (Texture is { } old)
        {
            using var encoder = session.Device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = $"{label}.grow" });
            for (var level = 0; level < 2; level++)
            {
                encoder.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = old, MipLevel = (uint)level },
                    new GpuTexelCopyTextureInfo { Texture = texture, MipLevel = (uint)level },
                    new GpuExtent3D(size >> level, size >> level, (uint)Layers));
            }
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
        _copies?.Dispose();
        _copies = null;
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
