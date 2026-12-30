using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Icicle.Gpu;
using Icicle.Render.Shaders;

namespace Icicle.Render.Textures;

/// <summary>Format and edge size of a <c>texture_2d_array</c> whose layers hold whole images.</summary>
public sealed record TexturePageGroup(GpuTextureFormat Format, int Size, int Layers = 1)
{
    public ulong LayerBytes()
    {
        var (blockWidth, blockHeight, blockBytes) = Format.BlockFootprint();
        return ((ulong)Size + blockWidth - 1UL) / blockWidth * (((ulong)Size + blockHeight - 1UL) / blockHeight) * blockBytes;
    }
}

public readonly record struct AtlasRegion(int Layer, int X, int Y, int Width, int Height);

public readonly record struct TexturePageSlotStats(int Used, int Capacity);

public readonly record struct TexturePageByteStats(ulong Used, ulong Capacity, ulong? Budget = null);

/// <summary>What one texture of the page cache, or the atlas, holds; a slot is a page of a Texture there and a whole layer here.</summary>
public sealed record TexturePageGroupStats(
    string Key,
    TexturePageSlotStats Slots,
    TexturePageByteStats Bytes,
    long? HoleArea = null);

/// <summary>
/// Every Texture a material can sample, behind the few bindings of <c>@group(bindGroup)</c>: <c>wrap</c> Textures are cut into
/// pages (<see cref="PagedTexture"/>) in a cache of compressed blocks and one of plain texels, <c>atlas</c> ones are packed on
/// shelves with their edges repeated around them, and the <c>renderTargets</c> layers take what Views draw. Generates the
/// <c>icicle_texture</c> WESL library that samples them all by Texture Handle.
/// </summary>
public sealed class TexturePages : IDisposable
{
    /// <summary>What the pages of <c>wrap</c> Textures may take when no Residency Budget is given.</summary>
    public const ulong DefaultBudget = 256UL << 20;

    /// <summary>Where in <c>@group(0)</c> a shader linked with <see cref="FeedbackCondition"/> has the buffer in which it marks the page table entries it looks up.</summary>
    internal const uint WantedBinding = 6;
    internal const string FeedbackCondition = "icicle_texture_feedback";

    // The order of the bindings behind the samplers, and the group a Texture Table entry names.
    private const int BlockGroups = 0;
    private const int TexelGroups = 2;
    private const int AtlasGroup = 4;
    private const int RenderTargetsGroup = 5;
    private const int GroupCount = 6;
    private const int FirstPageBinding = 3;

    // Slots along one side of a layer: about 4.5 MiB each way.
    private const int BlockSlotsAcross = 16;
    private const int TexelSlotsAcross = 8;

    private sealed class Shelf(int layer, int y, int height)
    {
        public readonly int Layer = layer;
        public readonly int Y = y;
        public readonly int Height = height;
        public int X;
    }

    private sealed class Atlas(TexturePageGroup config)
    {
        public readonly TexturePageGroup Config = config;
        public IGpuTexture? Texture;
        public int Capacity;
        public readonly List<Shelf> Shelves = [];
        public readonly List<int> Tops = [];
        public readonly List<AtlasRegion> Holes = [];
        public readonly List<TextureTableEntry> Images = [];
    }

    private readonly record struct Spot(int Layer, int X, int Y);

    // Disposed when its table buffer goes (GPU Session resource scope), on page growth, or with the pages; refilled after the latter two.
    private sealed class BindGroupPair : IDisposable
    {
        public IGpuBindGroup? WithoutRenderTargets;
        public IGpuBindGroup? WithRenderTargets;

        public void Dispose()
        {
            Interlocked.Exchange(ref WithRenderTargets, null)?.Dispose();
            Interlocked.Exchange(ref WithoutRenderTargets, null)?.Dispose();
        }
    }

    private readonly GpuSession _session;
    private readonly IGpuSampler[] _samplers;
    private readonly PageCache? _blocks;
    private readonly PageCache _texels;
    private readonly Atlas _atlas;
    private IGpuTexture _renderTargets;
    private readonly IGpuTexture _emptyPage;
    private TextureTableEntry? _white;
    private TextureTableEntry? _magenta;
    private int _pagesVersion;
    private int _bindGroupsVersion = -1;
    private readonly ConditionalWeakTable<IGpuBuffer, BindGroupPair> _bindGroups = new();

    public int RenderTargetGroup => RenderTargetsGroup;

    /// <summary>Monotonic counter incremented whenever page pixels may have changed.</summary>
    public int Revision { get; private set; }

    /// <summary>Records that a GPU pass copied into <see cref="RenderTargetTexture"/> this frame.</summary>
    public void MarkRenderTargetsWritten() => Revision++;
    public IGpuBindGroupLayout Layout { get; }
    public ShaderLibrary Library { get; }

    /// <summary>The bytes all pages of <c>wrap</c> Textures together may take.</summary>
    public ulong Budget
    {
        get;
        set
        {
            field = value;
            Streamer.Replan();
        }
    }

    /// <summary>Loads the pages of the Textures added with <see cref="AddStreamed"/>.</summary>
    public TextureStreamer Streamer { get; }

    /// <summary>The bytes the layers of the atlas may take; without it, as many layers as the device allows.</summary>
    public ulong? AtlasBudget { get; set; }
    public Action<IReadOnlyDictionary<TextureTableEntry, TextureTableEntry>>? OnRepack { get; set; }

    public TexturePages(GpuSession session, TexturePageGroup renderTargets, int bindGroup = 1, TexturePageGroup? atlas = null)
    {
        _session = session;
        Streamer = new TextureStreamer(session, this);
        Budget = DefaultBudget;
        _blocks = session.Features.Contains("texture-compression-bc")
            ? new PageCache(session, "icicle.texturePages.bc7", GpuTextureFormat.Bc7RgbaUnormSrgb, GpuTextureFormat.Bc7RgbaUnorm, BlockSlotsAcross)
            : session.Features.Contains("texture-compression-astc")
                ? new PageCache(session, "icicle.texturePages.astc", GpuTextureFormat.Astc4x4UnormSrgb, GpuTextureFormat.Astc4x4Unorm, BlockSlotsAcross)
                : null;
        _texels = new PageCache(session, "icicle.texturePages.rgba8", GpuTextureFormat.Rgba8UnormSrgb, GpuTextureFormat.Rgba8Unorm, TexelSlotsAcross);
        _atlas = new Atlas(atlas ?? new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 2048));

        _renderTargets = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.texturePages.renderTargets",
            Format = renderTargets.Format,
            Size = new GpuExtent3D((uint)renderTargets.Size, (uint)renderTargets.Size, (uint)renderTargets.Layers),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopyDst,
        });
        _emptyPage = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.texturePages.empty",
            Format = renderTargets.Format,
            Size = new GpuExtent3D(1, 1, 1),
            Usage = GpuTextureUsage.TextureBinding,
        });

        // Repeating is up to the shader.
        _samplers = [Sampler("linear", GpuFilterMode.Linear), Sampler("nearest", GpuFilterMode.Nearest)];
        IGpuSampler Sampler(string name, GpuFilterMode filter) => session.Device.CreateSampler(new GpuSamplerDescriptor
        {
            Label = $"icicle.texturePages.{name}",
            MagFilter = filter,
            MinFilter = filter,
            MipmapFilter = filter,
        });

        const GpuShaderStage vis = GpuShaderStage.Fragment | GpuShaderStage.Compute;
        var layoutEntries = new List<GpuBindGroupLayoutEntry>(FirstPageBinding + GroupCount)
        {
            new()
            {
                Binding = 0,
                Visibility = vis,
                Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage },
            },
        };
        for (var i = 0; i < _samplers.Length; i++)
        {
            layoutEntries.Add(new GpuBindGroupLayoutEntry
            {
                Binding = (uint)(1 + i),
                Visibility = vis,
                Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering },
            });
        }
        for (var i = 0; i < GroupCount; i++)
        {
            layoutEntries.Add(new GpuBindGroupLayoutEntry
            {
                Binding = (uint)(FirstPageBinding + i),
                Visibility = vis,
                Texture = new GpuTextureBindingLayout
                {
                    SampleType = GpuTextureSampleType.Float,
                    ViewDimension = GpuTextureViewDimension.D2Array,
                },
            });
        }
        Layout = session.Device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = PublishedResources.TexturePages,
            Entries = layoutEntries,
        });
        Library = SampleLibraries.GetOrAdd(bindGroup, BuildSampleLibrary);
    }

    /// <summary>The atlas, while an image is packed there.</summary>
    public IGpuTexture? AtlasTexture => _atlas.Texture;

    public IGpuTexture RenderTargetTexture => _renderTargets;

    /// <summary>Whether this GPU Session still holds the pages: neither they nor its device are gone.</summary>
    internal bool IsLive => _session.IsLive(_renderTargets) && !_session.Device.Lost.IsCompleted;

    /// <summary>Unbudgeted 1x1 white placeholder packed in the sRGB atlas.</summary>
    public TextureTableEntry White => _white ??= AddInternal(Solid([255, 255, 255, 255]), budgeted: false);

    /// <summary>Unbudgeted 1x1 magenta placeholder packed in the sRGB atlas.</summary>
    public TextureTableEntry Magenta => _magenta ??= AddInternal(Solid([255, 0, 255, 255]), budgeted: false);

    /// <summary>Places a Texture with all its pages, which stay until it is removed.</summary>
    public TextureTableEntry Add(BakedTexture texture) => AddInternal(texture, budgeted: true);

    /// <summary>
    /// Places a Texture of which only the tail stays: the <see cref="Streamer"/> loads its other pages, and takes them away again
    /// for others. <paramref name="read"/> reads the chunk of a tile that <paramref name="texture"/> does not hold.
    /// </summary>
    public TextureTableEntry AddStreamed(BakedTexture texture, Func<string, Task<byte[]>>? read) => AddInternal(texture, budgeted: true, streamed: true, read);

    private static BakedTexture Solid(byte[] rgba) => new()
    {
        ColorSpace = TextureColorSpace.Srgb,
        Usage = TextureUsage.Atlas,
        Sampler = SamplerKind.NearestClamp,
        SourceSize = (0, 0),
        PixelsPerUnit = 1f,
        Anchor = (0.5f, 0.5f),
        Width = 1,
        Height = 1,
        Levels = [rgba],
    };

    private TextureTableEntry AddInternal(BakedTexture texture, bool budgeted, bool streamed = false, Func<string, Task<byte[]>>? read = null)
    {
        var entry = texture.Usage == TextureUsage.Wrap ? AddPaged(texture, streamed, read) : AddPacked(texture, budgeted);
        var physical = (texture.SourceSize.Width / texture.PixelsPerUnit, texture.SourceSize.Height / texture.PixelsPerUnit);
        var placed = entry with { Size = physical };
        if (texture.Usage == TextureUsage.Atlas) _atlas.Images.Add(placed);
        Revision++;
        return placed;
    }

    private TextureTableEntry AddPaged(BakedTexture texture, bool streamed, Func<string, Task<byte[]>>? read)
    {
        var srgb = texture.ColorSpace == TextureColorSpace.Srgb;
        var (cache, group) = _blocks is not null && texture.EffectiveFormat.IsCompressed()
            ? (_blocks, BlockGroups)
            : (_texels, TexelGroups);
        var paged = new PagedTexture(cache, texture.Width, texture.Height);
        if (texture.FirstLevel + texture.Levels.Count != paged.LevelCount || texture.FirstLevel > (streamed ? paged.PagedLevels : 0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(texture),
                $"A {texture.Width}x{texture.Height} wrap Texture needs its {paged.LevelCount} mip levels, not {texture.Levels.Count} from level {texture.FirstLevel} on.");
        }
        TexturePage[] pages = streamed ? [paged.Tail] : [.. paged.Pages()];
        var needed = (ulong)pages.Length * cache.SlotBytes;
        if (PinnedBytes + needed > Budget)
        {
            throw new ArgumentOutOfRangeException(
                nameof(texture), $"The Texture Pages that have to stay need {PinnedBytes + needed} bytes, more than their Residency Budget of {Budget}.");
        }
        if (!TryMakeRoom(cache, pages.Length, evict: true))
            throw new ArgumentOutOfRangeException(nameof(texture), "The Texture Pages are full: they have as many layers as the device allows.");

        var format = cache.FormatOf(texture.ColorSpace);
        // The tail holds every level it needs; the levels that are streamed are converted tile by tile.
        var held = streamed
            ? texture with { Levels = [.. texture.Levels.Skip(paged.PagedLevels - texture.FirstLevel)], FirstLevel = paged.PagedLevels }
            : texture;
        held = BlockTextureCodec.TranscodeMipChain(held, format);
        try
        {
            foreach (var page in pages)
            {
                var slot = cache.Take();
                paged.Mount(page, slot);
                cache.Write(slot, page == paged.Tail
                    ? paged.TailOf(held, next: false)
                    : TextureTile.Cut(
                        held.Levels[page.Level], Math.Max(1, paged.Width >> page.Level), Math.Max(1, paged.Height >> page.Level), format,
                        page.X * PagedTexture.PageSize - PagedTexture.Border, page.Y * PagedTexture.PageSize - PagedTexture.Border,
                        PagedTexture.SlotSize, PagedTexture.SlotSize));
                if (page == paged.Tail) cache.Write(slot, paged.TailOf(held, next: true), level: 1);
            }
            if (streamed) Streamer.Add(paged, texture, format, read);
            else Streamer.Replan();
            cache.Submit();
        }
        catch
        {
            Streamer.Remove(paged);
            Free(paged);
            throw;
        }
        return new TextureTableEntry(group + (srgb ? 0 : 1), 0, texture.Sampler, Pages: paged);
    }

    /// <summary>Gives the pages that were mounted since the next mip level of their part.</summary>
    internal void SubmitNextLevels()
    {
        _texels.Submit();
        _blocks?.Submit();
    }

    private ulong UsedBytes => (ulong)_texels.Used * _texels.SlotBytes + (_blocks is null ? 0UL : (ulong)_blocks.Used * _blocks.SlotBytes);

    private ulong PinnedBytes => UsedBytes - Streamer.FreeableBytes;

    /// <summary>What the pages that have to stay leave of the budget, or of the layers the device allows if those are fewer.</summary>
    internal ulong BytesForStreaming
    {
        get
        {
            var cache = _blocks ?? _texels;
            var most = Math.Min(Budget, (ulong)_session.Device.Limits.MaxTextureArrayLayers * (ulong)cache.SlotsPerLayer * cache.SlotBytes);
            return most > PinnedBytes ? most - PinnedBytes : 0UL;
        }
    }

    /// <summary>
    /// Makes room for that many more pages within the Residency Budget and what the device allows, and returns whether there is
    /// any. Takes no page away for it when <paramref name="evict"/> is null, else those that are not wanted, and all that can go when it is true.
    /// </summary>
    internal bool TryMakeRoom(PageCache cache, int pages, bool? evict)
    {
        while (true)
        {
            var fits = UsedBytes + (ulong)pages * cache.SlotBytes <= Budget;
            if (fits && (cache.Used + pages <= cache.Capacity || TryGrow(cache, cache.Used + pages))) return true;
            // A page of the same cache leaves a slot as well as bytes.
            if (evict is not { } wanted || !(Streamer.Evict(cache, wanted) || (!fits && Streamer.Evict(null, wanted)))) return false;
        }
    }

    private bool TryGrow(PageCache cache, int slots)
    {
        var most = (int)_session.Device.Limits.MaxTextureArrayLayers;
        var layers = (slots + cache.SlotsPerLayer - 1) / cache.SlotsPerLayer;
        if (layers > most) return false;
        // Twice as many, so that adding Textures one by one does not copy the cache each time, but not past what the budget lets it use.
        var othersBytes = UsedBytes - (ulong)cache.Used * cache.SlotBytes;
        var useful = (int)Math.Min((ulong)most, ((Budget - othersBytes) / cache.SlotBytes + (ulong)cache.SlotsPerLayer - 1UL) / (ulong)cache.SlotsPerLayer);
        cache.Grow(Math.Max(layers, Math.Min(2 * cache.Layers, useful)));
        _pagesVersion++;
        return true;
    }

    private static void Free(PagedTexture paged)
    {
        foreach (var page in paged.Pages())
        {
            if (paged.SlotOf(page) >= 0) paged.Cache.Give(paged.Unmount(page));
        }
    }

    /// <summary>Pixels of an Image Target that take a meter: as many as those of a texture that says nothing else.</summary>
    private const float ImagePixelsPerUnit = 100f;

    public TextureTableEntry[] PlaceImages(IReadOnlyList<(uint Width, uint Height)> sizes)
    {
        if (sizes.Count == 0) return [];
        Revision++;
        var old = _renderTargets;
        var max = _session.Device.Limits.MaxTextureDimension2D;
        uint maxDim = 1;
        for (var i = 0; i < sizes.Count; i++)
        {
            if (sizes[i].Width > maxDim) maxDim = sizes[i].Width;
            if (sizes[i].Height > maxDim) maxDim = sizes[i].Height;
        }
        var size = old.Width;
        while (size < maxDim && size < max) size *= 2;
        size = Math.Min(size, max);
        var layers = old.DepthOrArrayLayers;
        while (layers < (uint)sizes.Count) layers *= 2;
        if (size != old.Width || layers != old.DepthOrArrayLayers)
        {
            _renderTargets = _session.CreateTexture(new GpuTextureDescriptor
            {
                Label = "icicle.texturePages.renderTargets",
                Format = old.Format,
                Size = new GpuExtent3D(size, size, layers),
                Usage = old.Usage,
            });
            old.Destroy();
            old.Dispose();
            _pagesVersion++;
        }
        var inv = 1f / size;
        var result = new TextureTableEntry[sizes.Count];
        for (var i = 0; i < sizes.Count; i++)
        {
            result[i] = new TextureTableEntry(
                RenderTargetGroup,
                i,
                SamplerKind.LinearClamp,
                new UvRect(0.5f * inv, 0.5f * inv, MathF.Max(0f, sizes[i].Width - 1f) * inv, MathF.Max(0f, sizes[i].Height - 1f) * inv),
                (sizes[i].Width / ImagePixelsPerUnit, sizes[i].Height / ImagePixelsPerUnit));
        }
        return result;
    }

    public void Remove(TextureTableEntry entry)
    {
        if (entry.Pages is { } paged)
        {
            Streamer.Remove(paged);
            Free(paged);
            return;
        }
        if (entry.Group != AtlasGroup) return;
        var rect = entry.Rect ?? UvRect.WholePage;
        for (var i = 0; i < _atlas.Images.Count; i++)
        {
            var e = _atlas.Images[i];
            if (e.Layer == entry.Layer && e.Rect is { } r && r.X == rect.X && r.Y == rect.Y)
            {
                _atlas.Images.RemoveAt(i);
                break;
            }
        }
        _atlas.Holes.Add(ComputeRegion(_atlas.Config.Size, entry));
    }

    /// <summary>The regions of the atlas whose image is gone and that no other image has taken yet.</summary>
    public IReadOnlyList<AtlasRegion> Holes => _atlas.Holes;

    public IReadOnlyList<TexturePageGroupStats> Stats()
    {
        var result = new List<TexturePageGroupStats>(3);
        foreach (var cache in new[] { _blocks, _texels })
        {
            if (cache is null) continue;
            result.Add(new TexturePageGroupStats(
                $"pages/{cache.Linear.ToWebGpuString()}",
                new TexturePageSlotStats(cache.Used, cache.Capacity),
                new TexturePageByteStats((ulong)cache.Used * cache.SlotBytes, (ulong)cache.Capacity * cache.SlotBytes, Budget)));
        }
        var layerBytes = _atlas.Config.LayerBytes();
        result.Add(new TexturePageGroupStats(
            "atlas",
            new TexturePageSlotStats(_atlas.Tops.Count, _atlas.Capacity),
            new TexturePageByteStats((ulong)_atlas.Tops.Count * layerBytes, (ulong)_atlas.Capacity * layerBytes, AtlasBudget),
            _atlas.Holes.Sum(static hole => (long)hole.Width * hole.Height)));
        return result;
    }

    public IGpuBindGroup GetBindGroup(IGpuBuffer table, bool sampleRenderTargets = true)
    {
        if (_bindGroupsVersion != _pagesVersion)
        {
            DisposeBindGroups();
            _bindGroupsVersion = _pagesVersion;
        }
        if (!_bindGroups.TryGetValue(table, out var pair))
        {
            pair = new BindGroupPair();
            _bindGroups.Add(table, pair);
            _session.DisposeWith(table, pair);
        }
        var cached = sampleRenderTargets ? pair.WithRenderTargets : pair.WithoutRenderTargets;
        if (cached is not null) return cached;

        var entries = new List<GpuBindGroupEntry>(FirstPageBinding + GroupCount)
        {
            GpuBindGroupEntry.FromBuffer(0, table),
        };
        for (var i = 0; i < _samplers.Length; i++)
            entries.Add(GpuBindGroupEntry.FromSampler((uint)(1 + i), _samplers[i]));

        var views = new List<IGpuTextureView>(GroupCount);
        void Bind(IGpuTexture? texture, GpuTextureFormat? format = null)
        {
            var view = (texture ?? _emptyPage).CreateView(new GpuTextureViewDescriptor
            {
                Dimension = GpuTextureViewDimension.D2Array,
                Format = texture is null ? null : format,
            });
            entries.Add(GpuBindGroupEntry.FromTextureView((uint)(FirstPageBinding + views.Count), view));
            views.Add(view);
        }
        IGpuBindGroup group;
        try
        {
            Bind(_blocks?.Texture, _blocks?.Srgb);
            Bind(_blocks?.Texture, _blocks?.Linear);
            Bind(_texels.Texture, _texels.Srgb);
            Bind(_texels.Texture, _texels.Linear);
            Bind(_atlas.Texture);
            Bind(sampleRenderTargets ? _renderTargets : null);

            group = _session.Device.CreateBindGroup(new GpuBindGroupDescriptor
            {
                Label = PublishedResources.TexturePages,
                Layout = Layout,
                Entries = entries,
            });
        }
        finally
        {
            foreach (var view in views) view.Dispose();
        }
        if (sampleRenderTargets) pair.WithRenderTargets = group;
        else pair.WithoutRenderTargets = group;
        return group;
    }

    private TextureTableEntry AddPacked(BakedTexture texture, bool budgeted)
    {
        var pages = _atlas;
        if (texture.ColorSpace == TextureColorSpace.Srgb != pages.Config.Format.IsSrgb())
            throw new ArgumentOutOfRangeException(nameof(texture), $"The atlas holds {pages.Config.Format.ToWebGpuString()} images, not {texture.ColorSpace.ToWireName()} ones.");
        var size = pages.Config.Size;
        var border = texture.Sampler.IsNearest() ? 1 : 2;
        var width = texture.Width + 2 * border;
        var height = texture.Height + 2 * border;
        if (width > size || height > size)
        {
            throw new ArgumentOutOfRangeException(
                nameof(texture),
                $"A {texture.Width}x{texture.Height} image with its {border}-pixel border does not fit a {size}x{size} atlas page.");
        }

        var spot = Shelve(pages.Shelves, pages.Tops, size, pages.Capacity, width, height);
        if (spot is null && pages.Holes.Count > 0 && Repack())
            spot = Shelve(pages.Shelves, pages.Tops, size, pages.Capacity, width, height);
        if (spot is null)
        {
            ReserveLayers(pages.Tops.Count + 1, budgeted);
            spot = Shelve(pages.Shelves, pages.Tops, size, pages.Capacity, width, height)
                ?? throw new InvalidOperationException("Failed to shelve image after reserving atlas layer.");
        }

        var source = texture.EffectiveFormat.IsCompressed()
            ? BlockTextureCodec.Decode(texture.Levels[0], texture.Width, texture.Height, texture.EffectiveFormat)
            : texture.Levels[0];
        var pixels = new byte[4 * width * height];
        for (var py = 0; py < height; py++)
        {
            var sy = Math.Clamp(py - border, 0, texture.Height - 1);
            for (var px = 0; px < width; px++)
            {
                var sx = Math.Clamp(px - border, 0, texture.Width - 1);
                var srcAt = 4 * (sy * texture.Width + sx);
                var dstAt = 4 * (py * width + px);
                pixels[dstAt] = source[srcAt];
                pixels[dstAt + 1] = source[srcAt + 1];
                pixels[dstAt + 2] = source[srcAt + 2];
                pixels[dstAt + 3] = source[srcAt + 3];
            }
        }
        _session.Device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo { Texture = pages.Texture!, Origin = new GpuOrigin3D((uint)spot.Value.X, (uint)spot.Value.Y, (uint)spot.Value.Layer) },
            pixels,
            new GpuTexelCopyBufferLayout { BytesPerRow = (uint)(4 * width) },
            new GpuExtent3D((uint)width, (uint)height, 1));

        return new TextureTableEntry(
            AtlasGroup,
            spot.Value.Layer,
            texture.Sampler,
            new UvRect(
                (float)(spot.Value.X + border) / size,
                (float)(spot.Value.Y + border) / size,
                (float)texture.Width / size,
                (float)texture.Height / size));
    }

    private void ReserveLayers(int layers, bool budgeted)
    {
        if (_atlas.Texture is not null && _atlas.Capacity >= layers) return;
        var most = (int)_session.Device.Limits.MaxTextureArrayLayers;
        if (layers > most)
            throw new ArgumentOutOfRangeException(nameof(layers), $"The atlas is full: it has {most} layers, the most the device allows.");

        var capacity = Math.Max(_atlas.Texture is null ? _atlas.Config.Layers : 2 * _atlas.Capacity, layers);
        capacity = Math.Min(capacity, most);
        if (budgeted && AtlasBudget is { } budget)
        {
            var layerBytes = _atlas.Config.LayerBytes();
            capacity = (int)Math.Min((ulong)capacity, budget / layerBytes);
            if (capacity < layers)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(layers), $"The atlas needs {(ulong)layers * layerBytes} bytes, more than its Residency Budget of {budget}.");
            }
        }

        var texture = CreateAtlasTexture(capacity);
        if (_atlas.Texture is { } old)
        {
            var size = (uint)_atlas.Config.Size;
            using var encoder = _session.Device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "icicle.texturePages.grow" });
            encoder.CopyTextureToTexture(
                new GpuTexelCopyTextureInfo { Texture = old },
                new GpuTexelCopyTextureInfo { Texture = texture },
                new GpuExtent3D(size, size, (uint)_atlas.Capacity));
            using var commands = encoder.Finish();
            _session.Device.Queue.Submit([commands]);
            old.Destroy();
            old.Dispose();
        }
        _atlas.Texture = texture;
        _atlas.Capacity = capacity;
        _pagesVersion++;
    }

    private IGpuTexture CreateAtlasTexture(int capacity) => _session.CreateTexture(new GpuTextureDescriptor
    {
        Label = "icicle.texturePages.atlas",
        Format = _atlas.Config.Format,
        Size = new GpuExtent3D((uint)_atlas.Config.Size, (uint)_atlas.Config.Size, (uint)capacity),
        Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
    });

    private bool Repack()
    {
        var pages = _atlas;
        var size = pages.Config.Size;
        var count = pages.Images.Count;
        var regions = new AtlasRegion[count];
        var order = new int[count];
        for (var i = 0; i < count; i++)
        {
            regions[i] = ComputeRegion(size, pages.Images[i]);
            order[i] = i;
        }
        Array.Sort(order, (a, b) => regions[b].Height.CompareTo(regions[a].Height));

        var shelves = new List<Shelf>();
        var tops = new List<int>();
        var spots = new Spot[count];
        foreach (var i in order)
        {
            var r = regions[i];
            var spot = Shelve(shelves, tops, size, pages.Capacity, r.Width, r.Height);
            if (spot is null) return false;
            spots[i] = spot.Value;
        }

        var texture = CreateAtlasTexture(pages.Capacity);
        using var encoder = _session.Device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "icicle.texturePages.repack" });
        var moves = new Dictionary<TextureTableEntry, TextureTableEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = pages.Images[i];
            var from = regions[i];
            var to = spots[i];
            encoder.CopyTextureToTexture(
                new GpuTexelCopyTextureInfo { Texture = pages.Texture!, Origin = new GpuOrigin3D((uint)from.X, (uint)from.Y, (uint)from.Layer) },
                new GpuTexelCopyTextureInfo { Texture = texture, Origin = new GpuOrigin3D((uint)to.X, (uint)to.Y, (uint)to.Layer) },
                new GpuExtent3D((uint)from.Width, (uint)from.Height, 1));
            var oldRect = entry.Rect ?? UvRect.WholePage;
            var newRect = oldRect with
            {
                X = oldRect.X + (float)(to.X - from.X) / size,
                Y = oldRect.Y + (float)(to.Y - from.Y) / size,
            };
            moves[entry] = entry with { Layer = to.Layer, Rect = newRect };
        }
        using var cmd = encoder.Finish();
        _session.Device.Queue.Submit([cmd]);
        if (pages.Texture is { } prevTex)
        {
            prevTex.Destroy();
            prevTex.Dispose();
        }
        pages.Texture = texture;
        _pagesVersion++;
        Revision++;

        pages.Shelves.Clear();
        pages.Shelves.AddRange(shelves);
        pages.Tops.Clear();
        pages.Tops.AddRange(tops);
        pages.Holes.Clear();
        for (var i = 0; i < count; i++) pages.Images[i] = moves[pages.Images[i]];
        if (_white is not null && moves.TryGetValue(_white, out var mw)) _white = mw;
        if (_magenta is not null && moves.TryGetValue(_magenta, out var mm)) _magenta = mm;
        OnRepack?.Invoke(moves);
        return true;
    }

    private static Spot? Shelve(List<Shelf> shelves, List<int> tops, int size, int layers, int width, int height)
    {
        Shelf? shelf = null;
        for (var i = 0; i < shelves.Count; i++)
        {
            var s = shelves[i];
            if (s.Height >= height && size - s.X >= width)
            {
                shelf = s;
                break;
            }
        }
        if (shelf is null)
        {
            var layer = -1;
            for (var i = 0; i < tops.Count; i++)
            {
                if (tops[i] + height <= size)
                {
                    layer = i;
                    break;
                }
            }
            if (layer < 0)
            {
                if (tops.Count >= layers) return null;
                layer = tops.Count;
                tops.Add(0);
            }
            shelf = new Shelf(layer, tops[layer], height);
            tops[layer] = shelf.Y + height;
            shelves.Add(shelf);
        }
        var x = shelf.X;
        shelf.X += width;
        return new Spot(shelf.Layer, x, shelf.Y);
    }

    private static AtlasRegion ComputeRegion(int size, TextureTableEntry entry)
    {
        var border = entry.Sampler.IsNearest() ? 1 : 2;
        var rect = entry.Rect ?? UvRect.WholePage;
        return new AtlasRegion(
            entry.Layer,
            (int)MathF.Round(rect.X * size) - border,
            (int)MathF.Round(rect.Y * size) - border,
            (int)MathF.Round(rect.Width * size) + 2 * border,
            (int)MathF.Round(rect.Height * size) + 2 * border);
    }

    private static readonly ConcurrentDictionary<int, ShaderLibrary> SampleLibraries = new();

    private static ShaderLibrary BuildSampleLibrary(int bindGroup)
    {
        string Fetch(int first, int count, Func<int, string> line)
        {
            var cases = new StringBuilder();
            for (var i = first; i < first + count; i++)
                cases.AppendLine($"    {(i == first + count - 1 ? "default" : $"case {i}u")}: {{ {line(i)} }}");
            return cases.ToString().TrimEnd();
        }
        var bindings = string.Join('\n', Enumerable.Range(0, GroupCount).Select(
            i => $"@group({bindGroup}) @binding({FirstPageBinding + i}) var page_group_{i}: texture_2d_array<f32>;"));
        var blockSize = $"{BlockSlotsAcross * PagedTexture.SlotSize}.0";
        var texelSize = $"{TexelSlotsAcross * PagedTexture.SlotSize}.0";
        return ShaderLibrary.GetOrAdd("icicle_texture", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = $$"""
// Two rows for each Texture Handle, then the page tables of the wrap Textures.
@group({{bindGroup}}) @binding(0) var<storage, read> texture_table: array<vec4u>;
@group({{bindGroup}}) @binding(1) var page_linear: sampler;
@group({{bindGroup}}) @binding(2) var page_nearest: sampler;
{{bindings}}
@if({{FeedbackCondition}}) @group(0) @binding({{WantedBinding}}) var<storage, read_write> wanted_pages: array<atomic<u32>>;

const clamped = 1u;
const nearest = 2u;
const page_size = {{PagedTexture.PageSize}}.0;
const slot_size = {{PagedTexture.SlotSize}}.0;
const border = {{PagedTexture.Border}}.0;

fn sample(handle: u32, uv: vec2f, ddx: vec2f, ddy: vec2f) -> vec4f {
  if (handle == 0u) { return vec4f(1.0); }
  let entry = texture_table[2u * handle];
  if (entry.x >= {{AtlasGroup}}u) { return sample_image(entry, handle, uv); }
  let size = size_of(entry);
  let dx = ddx * size;
  let dy = ddy * size;
  return sample_pages(entry, size, uv, 0.5 * log2(max(max(dot(dx, dx), dot(dy, dy)), 1e-12)));
}

fn sample_level(handle: u32, uv: vec2f, lod: f32) -> vec4f {
  if (handle == 0u) { return vec4f(1.0); }
  let entry = texture_table[2u * handle];
  if (entry.x >= {{AtlasGroup}}u) { return sample_image(entry, handle, uv); }
  return sample_pages(entry, size_of(entry), uv, lod);
}

fn size_of(entry: vec4u) -> vec2f {
  return vec2f(vec2u(1u) << ((vec2u(entry.w) >> vec2u(16u, 24u)) & vec2u(31u)));
}

fn sample_image(entry: vec4u, handle: u32, uv: vec2f) -> vec4f {
  let rect = bitcast<vec4f>(texture_table[2u * handle + 1u]);
  let at = rect.xy + uv * rect.zw;
  if ((entry.z & nearest) != 0u) {
    switch entry.x {
{{Fetch(AtlasGroup, 2, static i => $"return textureSampleLevel(page_group_{i}, page_nearest, at, entry.y, 0.0);")}}
    }
  }
  switch entry.x {
{{Fetch(AtlasGroup, 2, static i => $"return textureSampleLevel(page_group_{i}, page_linear, at, entry.y, 0.0);")}}
  }
}

// Blends the two mip levels around lod, which the slot of a page has both; where its own page is not there, a coarser one stands in.
fn sample_pages(entry: vec4u, size: vec2f, uv: vec2f, lod: f32) -> vec4f {
  let asked = clamp(select(lod, floor(lod + 0.5), (entry.z & nearest) != 0u), 0.0, f32((entry.w >> 8u) & 255u));
  let wanted = u32(asked);
  let paged = entry.w & 255u;
  var word = entry.y;
  var beyond = asked - f32(wanted);
  var texel = level_texel(entry.z, size, uv, wanted, 0.5);
  if (wanted < paged) {
    let across = 1u << (paged - 1u - wanted);
    let page = vec2u(texel / page_size);
    word += 1u + (0x55555555u & (across * across - 1u)) + page.y * across + page.x;
  }
  @if({{FeedbackCondition}}) atomicOr(&wanted_pages[word >> 5u], 1u << (word & 31u));
  let slot = texture_table[word >> 2u][word & 3u];
  let level = max(wanted, (slot >> 10u) & 15u);
  if (level > wanted) {
    beyond = 0.0;
    texel = level_texel(entry.z, size, uv, level, 0.5);
  }
  var corner = vec2f(vec2u(slot, slot >> 5u) & vec2u(31u)) * slot_size + border;
  if (level < paged) { corner -= page_size * floor(texel / page_size); } else { corner += tail_cell(level - paged); }
  let apart = (entry.z & clamped) != 0u && beyond > 0.0;
  let here = page_texel(entry.x, corner + texel, slot >> 14u, select(beyond, 0.0, apart));
  if (!apart) { return here; }
  // Half a texel of the next level is a whole one of this.
  let next = level_texel(entry.z, size, uv, level, 1.0);
  return mix(here, page_texel(entry.x, corner + next, slot >> 14u, 1.0), beyond);
}

fn page_texel(cache: u32, at: vec2f, layer: u32, level: f32) -> vec4f {
  switch cache {
{{Fetch(BlockGroups, 4, i => $"return textureSampleLevel(page_group_{i}, page_linear, at / {(i < TexelGroups ? blockSize : texelSize)}, layer, level);")}}
  }
}

// The texel of a level at uv; a clamped Texture ends that far from its edge.
fn level_texel(kind: u32, size: vec2f, uv: vec2f, level: u32, end: f32) -> vec2f {
  let across = max(size / f32(1u << level), vec2f(1.0));
  var texel = min(fract(uv) * across, across - 1.0 / 256.0);
  if ((kind & clamped) != 0u) { texel = clamp(uv * across, min(vec2f(end), 0.5 * across), max(across - end, 0.5 * across)); }
  return select(texel, floor(texel) + 0.5, (kind & nearest) != 0u);
}

// Where in the tail the levels are that share it, from the largest.
fn tail_cell(index: u32) -> vec2f {
  return vec2f((vec2u(0x{{PagedTexture.TailColumns:x}}u, 0x{{PagedTexture.TailRows:x}}u) >> vec2u(4u * index)) & vec2u(15u)) * 8.0;
}
""",
        });
    }

    private void DisposeBindGroups()
    {
        foreach (var (_, pair) in _bindGroups) pair.Dispose();
    }

    public void Dispose()
    {
        Streamer.Dispose();
        DisposeBindGroups();
        _blocks?.Dispose();
        _texels.Dispose();
        _atlas.Texture?.Destroy();
        _atlas.Texture?.Dispose();
        _renderTargets.Destroy();
        _renderTargets.Dispose();
        _emptyPage.Destroy();
        _emptyPage.Dispose();
        foreach (var s in _samplers) s.Dispose();
        Layout.Dispose();
    }
}
