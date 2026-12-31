using Icicle.Gpu;
using Icicle.Text;

namespace Icicle.UI;

/// <summary>Packed glyph coverage location in texels and bearing offset from the pen in device pixels.</summary>
public readonly record struct AtlasGlyph(
    int Page,
    int X,
    int Y,
    int Width,
    int Height,
    int Left,
    int Top);

public readonly record struct GlyphAtlasOptions(int PageSize = 1024, int MaxPages = 8);

/// <summary>
/// Packs 8-bit glyph coverage bitmaps from a <see cref="TextEngine"/> into an <c>r8unorm</c>
/// <c>texture_2d_array</c> using per-page skyline packing, whole-page LRU eviction, and dirty region uploads.
/// </summary>
public sealed class GlyphAtlas : IDisposable
{
    private readonly record struct GlyphKey(int Instance, int Glyph, int Size26_6, int Bin);

    private sealed class SkylineSegment(int x, int y, int width)
    {
        public int X = x;
        public int Y = y;
        public int Width = width;
    }

    private sealed class Entry(GlyphKey key, AtlasGlyph glyph)
    {
        public GlyphKey Key { get; } = key;
        public AtlasGlyph Glyph { get; } = glyph;
    }

    private sealed class Page(int size)
    {
        public readonly List<SkylineSegment> Skyline = [new(0, 0, size)];
        public readonly List<Entry> Entries = [];
        public int LastUsed = -1;
    }

    private readonly record struct PendingUpload(int Page, int X, int Y, int Width, int Height, byte[] Data);

    private readonly Dictionary<GlyphKey, Entry> _entries = [];
    private readonly HashSet<GlyphKey> _oversize = [];
    private readonly List<Page> _pages = [];
    private readonly List<IGpuTexture> _retired = [];
    private readonly Action<string>? _warn;
    private List<PendingUpload> _pending = [];
    private IGpuTexture? _texture;
    private IGpuDevice? _device;
    private int _frame;
    private bool _warned;

    public TextEngine Engine { get; }
    public int PageSize { get; }
    public int MaxPages { get; }
    public int Evictions { get; private set; }
    public int Generation { get; private set; }
    /// <summary>Total glyphs not placed because every page held glyphs drawn this frame.</summary>
    public int Dropped { get; private set; }
    public int Pages => _pages.Count;
    public int Glyphs => _entries.Count;

    public GlyphAtlas(TextEngine engine, GlyphAtlasOptions options = default, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var pageSize = options.PageSize <= 0 ? 1024 : options.PageSize;
        var maxPages = options.MaxPages <= 0 ? 8 : options.MaxPages;
        Engine = engine;
        PageSize = pageSize;
        MaxPages = maxPages;
        _warn = warn;
    }

    /// <summary>Advances the frame counter so glyphs packed in earlier frames may be evicted, and frees retired textures.</summary>
    public void NextFrame()
    {
        _frame++;
        for (var i = 0; i < _retired.Count; i++)
        {
            _retired[i].Destroy();
            _retired[i].Dispose();
        }
        _retired.Clear();
    }

    /// <summary>
    /// Looks up or rasterizes and packs <paramref name="glyph"/> at 26.6 fixed-point device pixels and subpixel
    /// <paramref name="bin"/> (<c>0..3</c>). Returns <see langword="null"/> when every page holds glyphs used this frame.
    /// </summary>
    public AtlasGlyph? Glyph(int instance, int glyph, int size26_6, int bin)
    {
        var key = new GlyphKey(instance, glyph, size26_6, bin);
        if (_entries.TryGetValue(key, out var hit))
        {
            if (hit.Glyph.Width > 0 && (uint)hit.Glyph.Page < (uint)_pages.Count)
            {
                _pages[hit.Glyph.Page].LastUsed = _frame;
            }
            return hit.Glyph;
        }
        if (_oversize.Contains(key))
        {
            return null;
        }
        var raster = Engine.Rasterize(instance, (uint)glyph, (uint)Math.Max(0, size26_6), (uint)bin);
        if (raster.Width == 0 || raster.Height == 0)
        {
            var empty = new AtlasGlyph(0, 0, 0, 0, 0, raster.Left, raster.Top);
            _entries[key] = new Entry(key, empty);
            return empty;
        }
        // One texel margin on every side plus one extra right texel for shifted subpixel bins.
        var w = raster.Width + 2 + (bin == 0 ? 0 : 1);
        var h = raster.Height + 2;
        if (w > PageSize || h > PageSize)
        {
            _oversize.Add(key);
            Warn($"Glyph {glyph} at {size26_6 / 64.0} px is {w}x{h} texels, larger than a {PageSize} px glyph atlas page; it is not drawn.");
            return null;
        }
        var placed = Place(w, h);
        if (placed is not { } pos)
        {
            Dropped++;
            if (!_warned)
            {
                _warned = true;
                Warn($"The glyph atlas is full of glyphs drawn this frame ({MaxPages} pages); some text shows from the next frame.");
            }
            return null;
        }
        var entry = new Entry(
            key,
            new AtlasGlyph(pos.Page, pos.X + 1, pos.Y + 1, raster.Width, raster.Height, raster.Left, raster.Top));
        var page = _pages[pos.Page];
        page.Entries.Add(entry);
        page.LastUsed = _frame;
        _entries[key] = entry;
        _pending.Add(new PendingUpload(pos.Page, pos.X + 1, pos.Y + 1, raster.Width, raster.Height, raster.Coverage));
        return entry.Glyph;
    }

    /// <summary>Marks the pages that <paramref name="list"/> samples as drawn this frame so they are not evicted.</summary>
    internal void MarkUsed(UiInstanceList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        foreach (var page in list.GlyphPages)
        {
            if ((uint)page < (uint)_pages.Count)
            {
                _pages[page].LastUsed = _frame;
            }
        }
    }

    /// <summary>Creates or grows the <c>r8unorm</c> texture array on <paramref name="device"/> and uploads pending glyphs.</summary>
    public IGpuTexture Sync(IGpuDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!ReferenceEquals(_device, device))
        {
            // shortcut: glyphs packed before the first sync on a new device draw blank for that frame.
            if (_device is not null)
            {
                Reset();
            }
            _device = device;
        }
        var layers = (uint)Math.Max(1, _pages.Count);
        var side = (uint)PageSize;
        if (_texture is null || _texture.DepthOrArrayLayers < layers)
        {
            var texture = device.CreateTexture(new GpuTextureDescriptor
            {
                Label = "icicle.ui.glyphAtlas",
                Size = new GpuExtent3D(side, side, layers),
                Format = GpuTextureFormat.R8Unorm,
                Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
            });
            if (_texture is not null)
            {
                using var encoder = device.CreateCommandEncoder(new GpuCommandEncoderDescriptor
                {
                    Label = "icicle.ui.glyphAtlas.grow",
                });
                encoder.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = _texture },
                    new GpuTexelCopyTextureInfo { Texture = texture },
                    new GpuExtent3D(side, side, _texture.DepthOrArrayLayers));
                using var cmd = encoder.Finish();
                device.Queue.Submit([cmd]);
                _retired.Add(_texture);
            }
            _texture = texture;
        }
        for (var i = 0; i < _pending.Count; i++)
        {
            var p = _pending[i];
            device.Queue.WriteTexture(
                new GpuTexelCopyTextureInfo
                {
                    Texture = _texture,
                    Origin = new GpuOrigin3D((uint)p.X, (uint)p.Y, (uint)p.Page),
                },
                p.Data,
                new GpuTexelCopyBufferLayout
                {
                    BytesPerRow = (uint)p.Width,
                    RowsPerImage = (uint)p.Height,
                },
                new GpuExtent3D((uint)p.Width, (uint)p.Height, 1));
        }
        _pending.Clear();
        return _texture;
    }

    public void Destroy()
    {
        _texture?.Destroy();
        _texture?.Dispose();
        for (var i = 0; i < _retired.Count; i++)
        {
            _retired[i].Destroy();
            _retired[i].Dispose();
        }
        _retired.Clear();
        Reset();
        _device = null;
    }

    public void Dispose() => Destroy();

    private void Warn(string msg)
    {
        if (_warn is not null)
        {
            _warn(msg);
        }
        else
        {
            Console.Error.WriteLine(msg);
        }
    }

    private void Reset()
    {
        Generation++;
        _entries.Clear();
        _pages.Clear();
        _pending.Clear();
        _texture = null;
    }

    private (int Page, int X, int Y)? Place(int w, int h)
    {
        for (var i = 0; i < _pages.Count; i++)
        {
            if (SkylineFit(_pages[i], w, h, PageSize) is { } at)
            {
                return (i, at.X, at.Y);
            }
        }
        if (_pages.Count < MaxPages)
        {
            var created = new Page(PageSize);
            _pages.Add(created);
            return SkylineFit(created, w, h, PageSize) is { } at ? (_pages.Count - 1, at.X, at.Y) : null;
        }
        var lru = -1;
        for (var i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].LastUsed == _frame)
            {
                continue;
            }
            if (lru < 0 || _pages[i].LastUsed < _pages[lru].LastUsed)
            {
                lru = i;
            }
        }
        if (lru < 0)
        {
            return null;
        }
        var victim = _pages[lru];
        for (var i = 0; i < victim.Entries.Count; i++)
        {
            _entries.Remove(victim.Entries[i].Key);
        }
        if (_pending.Count > 0)
        {
            var kept = new List<PendingUpload>(_pending.Count);
            for (var i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].Page != lru)
                {
                    kept.Add(_pending[i]);
                }
            }
            _pending = kept;
        }
        var fresh = new Page(PageSize);
        _pages[lru] = fresh;
        Evictions++;
        Generation++;
        return SkylineFit(fresh, w, h, PageSize) is { } fitted ? (lru, fitted.X, fitted.Y) : null;
    }

    private static (int X, int Y)? SkylineFit(Page page, int w, int h, int size)
    {
        var skyline = page.Skyline;
        var bestIndex = -1;
        var bestX = 0;
        var bestY = int.MaxValue;
        for (var i = 0; i < skyline.Count; i++)
        {
            var x = skyline[i].X;
            if (x + w > size)
            {
                break;
            }
            var y = 0;
            var covered = 0;
            for (var j = i; covered < w; j++)
            {
                var s = skyline[j];
                if (s.Y > y)
                {
                    y = s.Y;
                }
                covered = s.X + s.Width - x;
            }
            if (y + h <= size && y < bestY)
            {
                bestX = x;
                bestY = y;
                bestIndex = i;
            }
        }
        if (bestIndex < 0)
        {
            return null;
        }
        var endX = bestX + w;
        var jEnd = bestIndex;
        while (jEnd < skyline.Count)
        {
            var s = skyline[jEnd];
            if (s.X + s.Width <= endX)
            {
                jEnd++;
                continue;
            }
            if (s.X < endX)
            {
                s.Width -= endX - s.X;
                s.X = endX;
            }
            break;
        }
        skyline.RemoveRange(bestIndex, jEnd - bestIndex);
        skyline.Insert(bestIndex, new SkylineSegment(bestX, bestY + h, w));
        return (bestX, bestY);
    }
}
