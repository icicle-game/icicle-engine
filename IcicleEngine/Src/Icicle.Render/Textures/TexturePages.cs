using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Icicle.Gpu;
using Icicle.Render.Shaders;

namespace Icicle.Render.Textures;

/// <summary>Configuration of one <c>texture_2d_array</c> page group sharing format and edge size.</summary>
public sealed record TexturePageGroup(
    GpuTextureFormat Format,
    int Size,
    int Layers = 1,
    TextureUsage Usage = TextureUsage.Wrap)
{
    public string Key => $"{Usage.ToWireName()}/{Format.ToWebGpuString()}/{Size}";

    public ulong LayerBytes()
    {
        var (bw, bh, blockBytes) = Format.BlockFootprint();
        ulong LevelBytes(int s)
        {
            var bx = ((ulong)s + bw - 1UL) / bw;
            var by = ((ulong)s + bh - 1UL) / bh;
            return bx * by * blockBytes;
        }
        if (Usage == TextureUsage.Atlas) return LevelBytes(Size);
        ulong bytes = 0;
        for (var s = Size; s >= 1; s >>= 1) bytes += LevelBytes(s);
        return bytes;
    }
}

public readonly record struct AtlasRegion(int Layer, int X, int Y, int Width, int Height);

public readonly record struct TexturePageLayerStats(int Used, int Capacity);

public readonly record struct TexturePageByteStats(ulong Used, ulong Capacity, ulong? Budget = null);

public sealed record TexturePageGroupStats(
    string Key,
    TexturePageLayerStats Layers,
    TexturePageByteStats Bytes,
    long? HoleArea = null);

/// <summary>
/// Manages GPU <c>texture_2d_array</c> page groups bound at <c>@group(bindGroup)</c>:
/// 9 default asset groups (<c>wrap</c> 256/512/1024/2048 x sRGB/linear + <c>atlas</c> 2048 sRGB),
/// a dynamic <c>renderTargets</c> group, unbudgeted white/magenta placeholders, shelf packing with
/// edge borders + tallest-first repack, and the generated <c>icicle_texture</c> WESL library.
/// </summary>
public sealed class TexturePages : IDisposable
{
    public static readonly IReadOnlyList<TexturePageGroup> DefaultGroups = BuildDefaultGroups();

    private static readonly int FirstPageBinding = 1 + SamplerKindExtensions.All.Length;

    /// <summary>
    /// Builds the 9 default asset page groups using the best GPU-native block format supported by
    /// <paramref name="features"/> for 512/1024/2048 wrap tiers while keeping 256 wrap tiers and the
    /// 2048 atlas uncompressed, preserving the exact 10-binding <c>@group(1)</c> budget.
    /// </summary>
    public static IReadOnlyList<TexturePageGroup> DefaultGroupsFor(IReadOnlySet<string> features)
    {
        ArgumentNullException.ThrowIfNull(features);
        GpuTextureFormat largeSrgb;
        GpuTextureFormat largeLinear;
        if (features.Contains("texture-compression-bc"))
        {
            largeSrgb = GpuTextureFormat.Bc7RgbaUnormSrgb;
            largeLinear = GpuTextureFormat.Bc7RgbaUnorm;
        }
        else if (features.Contains("texture-compression-astc"))
        {
            largeSrgb = GpuTextureFormat.Astc4x4UnormSrgb;
            largeLinear = GpuTextureFormat.Astc4x4Unorm;
        }
        else
        {
            return DefaultGroups;
        }

        return
        [
            new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 256, 1, TextureUsage.Wrap),
            new TexturePageGroup(GpuTextureFormat.Rgba8Unorm, 256, 1, TextureUsage.Wrap),
            new TexturePageGroup(largeSrgb, 512, 1, TextureUsage.Wrap),
            new TexturePageGroup(largeLinear, 512, 1, TextureUsage.Wrap),
            new TexturePageGroup(largeSrgb, 1024, 1, TextureUsage.Wrap),
            new TexturePageGroup(largeLinear, 1024, 1, TextureUsage.Wrap),
            new TexturePageGroup(largeSrgb, 2048, 1, TextureUsage.Wrap),
            new TexturePageGroup(largeLinear, 2048, 1, TextureUsage.Wrap),
            new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 2048, 1, TextureUsage.Atlas),
        ];
    }

    private static TexturePageGroup[] BuildDefaultGroups()
    {
        int[] sizes = [256, 512, 1024, 2048];
        GpuTextureFormat[] formats = [GpuTextureFormat.Rgba8UnormSrgb, GpuTextureFormat.Rgba8Unorm];
        var list = new List<TexturePageGroup>(9);
        foreach (var size in sizes)
        {
            foreach (var format in formats)
                list.Add(new TexturePageGroup(format, size, 1, TextureUsage.Wrap));
        }
        list.Add(new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 2048, 1, TextureUsage.Atlas));
        return [.. list];
    }

    private sealed class Shelf(int layer, int y, int height)
    {
        public readonly int Layer = layer;
        public readonly int Y = y;
        public readonly int Height = height;
        public int X;
    }

    private sealed class Pages(TexturePageGroup config)
    {
        public readonly TexturePageGroup Config = config;
        public IGpuTexture? Texture;
        public int Capacity;
        public readonly List<int> Free = [];
        public int Used;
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
    private readonly Pages[] _pages;
    private IGpuTexture _renderTargets;
    private readonly IGpuTexture _emptyPage;
    private TextureTableEntry? _white;
    private TextureTableEntry? _magenta;
    private int _pagesVersion;
    private int _bindGroupsVersion = -1;
    private readonly ConditionalWeakTable<IGpuBuffer, BindGroupPair> _bindGroups = new();

    public int RenderTargetGroup { get; }

    /// <summary>Monotonic counter incremented whenever page pixels may have changed.</summary>
    public int Revision { get; private set; }

    /// <summary>Records that a GPU pass copied into <see cref="RenderTargetTexture"/> this frame.</summary>
    public void MarkRenderTargetsWritten() => Revision++;
    public IGpuBindGroupLayout Layout { get; }
    public ShaderLibrary Library { get; }
    public IReadOnlyDictionary<string, ulong> Budgets { get; set; } = new Dictionary<string, ulong>(StringComparer.Ordinal);
    public Action<IReadOnlyDictionary<TextureTableEntry, TextureTableEntry>>? OnRepack { get; set; }

    public TexturePages(
        GpuSession session,
        TexturePageGroup renderTargets,
        int bindGroup = 1,
        IReadOnlyList<TexturePageGroup>? groups = null)
    {
        _session = session;
        var assetGroups = groups ?? DefaultGroupsFor(session.Features);
        _pages = new Pages[assetGroups.Count];
        for (var i = 0; i < assetGroups.Count; i++) _pages[i] = new Pages(assetGroups[i]);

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
        RenderTargetGroup = assetGroups.Count;

        _samplers = new IGpuSampler[SamplerKindExtensions.All.Length];
        for (var i = 0; i < _samplers.Length; i++)
        {
            var kind = SamplerKindExtensions.All[i];
            var filter = kind.IsNearest() ? GpuFilterMode.Nearest : GpuFilterMode.Linear;
            var addr = kind.IsRepeat() ? GpuAddressMode.Repeat : GpuAddressMode.ClampToEdge;
            _samplers[i] = session.Device.CreateSampler(new GpuSamplerDescriptor
            {
                Label = $"icicle.{kind.ToWireName()}",
                MagFilter = filter,
                MinFilter = filter,
                MipmapFilter = filter,
                AddressModeU = addr,
                AddressModeV = addr,
            });
        }

        const GpuShaderStage vis = GpuShaderStage.Fragment | GpuShaderStage.Compute;
        var layoutEntries = new List<GpuBindGroupLayoutEntry>(1 + _samplers.Length + assetGroups.Count + 1)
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
        for (var i = 0; i < assetGroups.Count + 1; i++)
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
        Library = BuildSampleLibrary(assetGroups.Count + 1, bindGroup);
    }

    public IReadOnlyList<IGpuTexture> Groups
    {
        get
        {
            var list = new IGpuTexture[_pages.Length + 1];
            for (var i = 0; i < _pages.Length; i++) list[i] = _pages[i].Texture ?? _emptyPage;
            list[_pages.Length] = _renderTargets;
            return list;
        }
    }

    public IGpuTexture RenderTargetTexture => _renderTargets;

    /// <summary>Whether this GPU Session still holds the pages: neither they nor its device are gone.</summary>
    internal bool IsLive => _session.IsLive(_renderTargets) && !_session.Device.Lost.IsCompleted;

    /// <summary>Unbudgeted 1x1 white placeholder packed in the sRGB atlas.</summary>
    public TextureTableEntry White => _white ??= AddInternal(Solid([255, 255, 255, 255]), budgeted: false);

    internal bool TryGetWhite(out TextureTableEntry? white)
    {
        if (_white is not null)
        {
            white = _white;
            return true;
        }
        if (!_session.IsLive(_renderTargets) || _session.Device.Lost.IsCompleted || !HasSrgbAtlasGroup())
        {
            white = null;
            return false;
        }
        try
        {
            white = White;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            white = null;
            return false;
        }
    }

    private bool HasSrgbAtlasGroup()
    {
        for (var i = 0; i < _pages.Length; i++)
        {
            var cfg = _pages[i].Config;
            if (cfg.Usage == TextureUsage.Atlas && cfg.Format.IsSrgb())
                return true;
        }
        return false;
    }

    /// <summary>Unbudgeted 1x1 magenta placeholder packed in the sRGB atlas.</summary>
    public TextureTableEntry Magenta => _magenta ??= AddInternal(Solid([255, 0, 255, 255]), budgeted: false);

    public TextureTableEntry Add(BakedTexture texture) => AddInternal(texture, budgeted: true);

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

    private TextureTableEntry AddInternal(BakedTexture texture, bool budgeted)
    {
        var isSrgb = texture.ColorSpace == TextureColorSpace.Srgb;
        var effectiveFormat = texture.EffectiveFormat;
        var isWrap = texture.Usage == TextureUsage.Wrap;
        var index = -1;
        for (var i = 0; i < _pages.Length; i++)
        {
            var cfg = _pages[i].Config;
            if (cfg.Usage != texture.Usage || cfg.Format.IsSrgb() != isSrgb)
                continue;
            if (isWrap && (cfg.Size != texture.Width || cfg.Size != texture.Height))
                continue;
            if (cfg.Format == effectiveFormat)
            {
                index = i;
                break;
            }
            if (index < 0)
                index = i;
        }
        if (index < 0)
        {
            var sizeMsg = isWrap ? $" of {texture.Width}x{texture.Height}" : "";
            throw new ArgumentOutOfRangeException(
                nameof(texture),
                $"No Texture Page Group holds {texture.Usage.ToWireName()} {effectiveFormat.ToWebGpuString()} Textures{sizeMsg}.");
        }

        // Pre-check layer & budget feasibility before spending CPU time on block compression.
        if (isWrap)
        {
            var pages = _pages[index];
            var nextLayers = (pages.Free.Count > 0 ? pages.Free[^1] : pages.Used) + 1;
            ComputeTargetCapacity(index, nextLayers, budgeted: true);
        }

        var targetFormat = _pages[index].Config.Format;
        var upload = isWrap && effectiveFormat != targetFormat
            ? BlockTextureCodec.TranscodeMipChain(texture, targetFormat)
            : texture;
        var entry = isWrap ? AddWhole(index, upload) : AddPacked(index, upload, budgeted);
        var physical = (texture.SourceSize.Width / texture.PixelsPerUnit, texture.SourceSize.Height / texture.PixelsPerUnit);
        var placed = entry with { Size = physical };
        if (!isWrap) _pages[index].Images.Add(placed);
        Revision++;
        return placed;
    }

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
                new UvRect(0.5f * inv, 0.5f * inv, MathF.Max(0f, sizes[i].Width - 1f) * inv, MathF.Max(0f, sizes[i].Height - 1f) * inv));
        }
        return result;
    }

    public void Remove(TextureTableEntry entry)
    {
        if ((uint)entry.Group >= (uint)_pages.Length) return;
        var pages = _pages[entry.Group];
        if (pages.Config.Usage == TextureUsage.Wrap)
        {
            pages.Free.Add(entry.Layer);
            return;
        }
        var rect = entry.Rect ?? UvRect.WholePage;
        for (var i = 0; i < pages.Images.Count; i++)
        {
            var e = pages.Images[i];
            if (e.Layer == entry.Layer && e.Rect is { } r && r.X == rect.X && r.Y == rect.Y)
            {
                pages.Images.RemoveAt(i);
                break;
            }
        }
        pages.Holes.Add(ComputeRegion(pages.Config.Size, entry));
    }

    public IReadOnlyList<AtlasRegion> Holes(int group) =>
        (uint)group < (uint)_pages.Length ? _pages[group].Holes : [];

    public IReadOnlyList<TexturePageGroupStats> Stats()
    {
        var result = new TexturePageGroupStats[_pages.Length];
        for (var i = 0; i < _pages.Length; i++)
        {
            var p = _pages[i];
            var key = p.Config.Key;
            var isWrap = p.Config.Usage == TextureUsage.Wrap;
            var usedLayers = isWrap ? p.Used - p.Free.Count : p.Tops.Count;
            var per = p.Config.LayerBytes();
            ulong? budget = TryGetBudget(p.Config, out var b) ? b : null;
            long? holeArea = null;
            if (!isWrap)
            {
                long area = 0;
                foreach (var h in p.Holes) area += (long)h.Width * h.Height;
                holeArea = area;
            }
            result[i] = new TexturePageGroupStats(
                key,
                new TexturePageLayerStats(usedLayers, p.Capacity),
                new TexturePageByteStats((ulong)usedLayers * per, (ulong)p.Capacity * per, budget),
                holeArea);
        }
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

        var entries = new List<GpuBindGroupEntry>(1 + _samplers.Length + _pages.Length + 1)
        {
            GpuBindGroupEntry.FromBuffer(0, table),
        };
        for (var i = 0; i < _samplers.Length; i++)
            entries.Add(GpuBindGroupEntry.FromSampler((uint)(1 + i), _samplers[i]));

        var arrayView = new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array };
        var tempViews = new IGpuTextureView[_pages.Length + 1];
        IGpuBindGroup group;
        try
        {
            for (var i = 0; i < _pages.Length; i++)
            {
                var tex = _pages[i].Texture ?? _emptyPage;
                var view = tex.CreateView(arrayView);
                tempViews[i] = view;
                entries.Add(GpuBindGroupEntry.FromTextureView((uint)(FirstPageBinding + i), view));
            }
            var rtTex = sampleRenderTargets ? _renderTargets : _emptyPage;
            var rtView = rtTex.CreateView(arrayView);
            tempViews[_pages.Length] = rtView;
            entries.Add(GpuBindGroupEntry.FromTextureView((uint)(FirstPageBinding + _pages.Length), rtView));

            group = _session.Device.CreateBindGroup(new GpuBindGroupDescriptor
            {
                Label = PublishedResources.TexturePages,
                Layout = Layout,
                Entries = entries,
            });
        }
        finally
        {
            for (var i = 0; i < tempViews.Length; i++)
                tempViews[i]?.Dispose();
        }
        if (sampleRenderTargets) pair.WithRenderTargets = group;
        else pair.WithoutRenderTargets = group;
        return group;
    }

    private TextureTableEntry AddWhole(int group, BakedTexture texture)
    {
        var pages = _pages[group];
        var layer = pages.Free.Count > 0 ? pages.Free[^1] : pages.Used;
        var page = Reserve(group, layer + 1, budgeted: true);
        var (bw, bh, blockBytes) = pages.Config.Format.BlockFootprint();
        var mipCount = Math.Min(texture.Levels.Count, (int)page.MipLevelCount);

        for (var mip = 0; mip < mipCount; mip++)
        {
            var mipW = (uint)Math.Max(1, texture.Width >> mip);
            var mipH = (uint)Math.Max(1, texture.Height >> mip);
            var blocksX = (mipW + bw - 1u) / bw;
            var blocksY = (mipH + bh - 1u) / bh;
            _session.Device.Queue.WriteTexture(
                new GpuTexelCopyTextureInfo { Texture = page, MipLevel = (uint)mip, Origin = new GpuOrigin3D(0, 0, (uint)layer) },
                texture.Levels[mip],
                new GpuTexelCopyBufferLayout { BytesPerRow = blocksX * blockBytes, RowsPerImage = blocksY },
                new GpuExtent3D(blocksX * bw, blocksY * bh, 1));
        }

        if (pages.Free.Count > 0) pages.Free.RemoveAt(pages.Free.Count - 1);
        else pages.Used++;
        return new TextureTableEntry(group, layer, texture.Sampler);
    }

    private TextureTableEntry AddPacked(int group, BakedTexture texture, bool budgeted)
    {
        var pages = _pages[group];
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
        if (spot is null && pages.Holes.Count > 0 && Repack(group))
            spot = Shelve(pages.Shelves, pages.Tops, size, pages.Capacity, width, height);
        if (spot is null)
        {
            Reserve(group, pages.Tops.Count + 1, budgeted);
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
            group,
            spot.Value.Layer,
            texture.Sampler,
            new UvRect(
                (float)(spot.Value.X + border) / size,
                (float)(spot.Value.Y + border) / size,
                (float)texture.Width / size,
                (float)texture.Height / size));
    }

    private bool TryGetBudget(TexturePageGroup cfg, out ulong budget)
    {
        if (Budgets.Count == 0)
        {
            budget = 0;
            return false;
        }
        if (Budgets.TryGetValue(cfg.Key, out budget))
            return true;
        var usage = cfg.Usage.ToWireName();
        var isSrgb = cfg.Format.IsSrgb();
        if (Budgets.TryGetValue($"{usage}/{(isSrgb ? "srgb" : "linear")}/{cfg.Size}", out budget))
            return true;
        if (cfg.Format.IsCompressed() &&
            Budgets.TryGetValue($"{usage}/{(isSrgb ? "rgba8unorm-srgb" : "rgba8unorm")}/{cfg.Size}", out budget))
            return true;
        budget = 0;
        return false;
    }

    private int ComputeTargetCapacity(int group, int layers, bool budgeted)
    {
        var pages = _pages[group];
        if (pages.Texture is not null && pages.Capacity >= layers)
            return pages.Capacity;

        var max = (int)_session.Device.Limits.MaxTextureArrayLayers;
        if (layers > max)
        {
            throw new ArgumentOutOfRangeException(
                nameof(layers),
                $"Texture Page Group {group} is full: it has {max} layers, the most the device allows.");
        }

        var cfg = pages.Config;
        var capacity = Math.Max(1, pages.Texture is not null ? 2 * pages.Capacity : cfg.Layers);
        while (capacity < layers) capacity *= 2;
        capacity = Math.Min(capacity, max);

        if (budgeted && TryGetBudget(cfg, out var budget))
        {
            var perLayer = cfg.LayerBytes();
            var allowed = (int)Math.Min((ulong)int.MaxValue, budget / perLayer);
            capacity = Math.Min(capacity, allowed);
            if (capacity < layers)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(layers),
                    $"Texture Page Group {cfg.Key} needs {(ulong)layers * perLayer} bytes, more than its Residency Budget of {budget}.");
            }
        }

        return capacity;
    }

    private IGpuTexture Reserve(int group, int layers, bool budgeted)
    {
        var pages = _pages[group];
        if (pages.Texture is not null && pages.Capacity >= layers) return pages.Texture;

        var device = _session.Device;
        var cfg = pages.Config;
        var capacity = ComputeTargetCapacity(group, layers, budgeted);

        var texture = CreatePagesTexture(group, capacity);
        var old = pages.Texture;
        if (old is not null)
        {
            var (bw, bh, _) = cfg.Format.BlockFootprint();
            using var encoder = device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "icicle.texturePages.grow" });
            for (uint mip = 0; mip < texture.MipLevelCount; mip++)
            {
                var mipSize = (uint)Math.Max(1, cfg.Size >> (int)mip);
                var copyW = ((mipSize + bw - 1u) / bw) * bw;
                var copyH = ((mipSize + bh - 1u) / bh) * bh;
                encoder.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = old, MipLevel = mip },
                    new GpuTexelCopyTextureInfo { Texture = texture, MipLevel = mip },
                    new GpuExtent3D(copyW, copyH, (uint)pages.Capacity));
            }
            using var cmd = encoder.Finish();
            device.Queue.Submit([cmd]);
            old.Destroy();
            old.Dispose();
        }
        pages.Texture = texture;
        pages.Capacity = capacity;
        _pagesVersion++;
        return texture;
    }

    private IGpuTexture CreatePagesTexture(int group, int capacity)
    {
        var cfg = _pages[group].Config;
        var mipLevels = cfg.Usage == TextureUsage.Wrap
            ? (uint)(BitOperations.Log2((uint)cfg.Size) + 1)
            : 1u;
        return _session.CreateTexture(new GpuTextureDescriptor
        {
            Label = $"icicle.texturePages.{group}",
            Format = cfg.Format,
            Size = new GpuExtent3D((uint)cfg.Size, (uint)cfg.Size, (uint)capacity),
            MipLevelCount = mipLevels,
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        });
    }

    private bool Repack(int group)
    {
        var pages = _pages[group];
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

        var texture = CreatePagesTexture(group, pages.Capacity);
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

    private static readonly ConcurrentDictionary<(int GroupCount, int BindGroup), ShaderLibrary> SampleLibraries = new();

    private static ShaderLibrary BuildSampleLibrary(int groupCount, int bindGroup) =>
        SampleLibraries.GetOrAdd((groupCount, bindGroup), static key => BuildSampleLibraryCore(key.GroupCount, key.BindGroup));

    private static ShaderLibrary BuildSampleLibraryCore(int groupCount, int bindGroup)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"@group({bindGroup}) @binding(0) var<storage, read> texture_table: array<vec4u>;");
        for (var i = 0; i < SamplerKindExtensions.All.Length; i++)
            sb.AppendLine($"@group({bindGroup}) @binding({1 + i}) var {SamplerKindExtensions.All[i].ToWgslName()}: sampler;");
        for (var i = 0; i < groupCount; i++)
            sb.AppendLine($"@group({bindGroup}) @binding({FirstPageBinding + i}) var page_group_{i}: texture_2d_array<f32>;");

        sb.AppendLine();
        sb.AppendLine("fn sample_page(page: texture_2d_array<f32>, kind: u32, uv: vec2f, layer: u32, ddx: vec2f, ddy: vec2f) -> vec4f {");
        sb.AppendLine("  switch kind {");
        for (var i = 0; i < SamplerKindExtensions.All.Length; i++)
        {
            var tag = i == SamplerKindExtensions.All.Length - 1 ? "default" : $"case {i}u";
            var name = SamplerKindExtensions.All[i].ToWgslName();
            sb.AppendLine($"    {tag}: {{ return textureSampleGrad(page, {name}, uv, layer, ddx, ddy); }}");
        }
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("fn sample(handle: u32, uv: vec2f, ddx: vec2f, ddy: vec2f) -> vec4f {");
        sb.AppendLine("  if (handle == 0u) { return vec4f(1.0); }");
        sb.AppendLine("  let entry = texture_table[2u * handle];");
        sb.AppendLine("  let rect = bitcast<vec4f>(texture_table[2u * handle + 1u]);");
        sb.AppendLine("  let at = rect.xy + uv * rect.zw;");
        sb.AppendLine("  let dx = ddx * rect.zw;");
        sb.AppendLine("  let dy = ddy * rect.zw;");
        sb.AppendLine("  switch entry.x {");
        for (var i = 0; i < groupCount; i++)
        {
            var tag = i == groupCount - 1 ? "default" : $"case {i}u";
            sb.AppendLine($"    {tag}: {{ return sample_page(page_group_{i}, entry.z, at, entry.y, dx, dy); }}");
        }
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("fn sample_page_level(page: texture_2d_array<f32>, kind: u32, uv: vec2f, layer: u32, lod: f32) -> vec4f {");
        sb.AppendLine("  switch kind {");
        for (var i = 0; i < SamplerKindExtensions.All.Length; i++)
        {
            var tag = i == SamplerKindExtensions.All.Length - 1 ? "default" : $"case {i}u";
            var name = SamplerKindExtensions.All[i].ToWgslName();
            sb.AppendLine($"    {tag}: {{ return textureSampleLevel(page, {name}, uv, layer, lod); }}");
        }
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("fn sample_level(handle: u32, uv: vec2f, lod: f32) -> vec4f {");
        sb.AppendLine("  if (handle == 0u) { return vec4f(1.0); }");
        sb.AppendLine("  let entry = texture_table[2u * handle];");
        sb.AppendLine("  let rect = bitcast<vec4f>(texture_table[2u * handle + 1u]);");
        sb.AppendLine("  let at = rect.xy + uv * rect.zw;");
        sb.AppendLine("  switch entry.x {");
        for (var i = 0; i < groupCount; i++)
        {
            var tag = i == groupCount - 1 ? "default" : $"case {i}u";
            sb.AppendLine($"    {tag}: {{ return sample_page_level(page_group_{i}, entry.z, at, entry.y, lod); }}");
        }
        sb.AppendLine("  }");
        sb.AppendLine("}");

        return ShaderLibrary.GetOrAdd(
            "icicle_texture",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["./lib.wesl"] = sb.ToString() });
    }

    private void DisposeBindGroups()
    {
        foreach (var (_, pair) in _bindGroups) pair.Dispose();
    }

    public void Dispose()
    {
        DisposeBindGroups();
        foreach (var p in _pages)
        {
            if (p.Texture is { } pt)
            {
                pt.Destroy();
                pt.Dispose();
            }
        }
        _renderTargets.Destroy();
        _renderTargets.Dispose();
        _emptyPage.Destroy();
        _emptyPage.Dispose();
        foreach (var s in _samplers) s.Dispose();
        Layout.Dispose();
    }
}
