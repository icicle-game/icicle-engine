using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Render.Textures;

/// <summary>What the streamed Textures hold: pages they have, want by the last reckoning, hold, and are waiting for, and tiles that could not be read.</summary>
public readonly record struct TextureStreamingStats(int Total, int Wanted, int Resident, int LoadingTiles, int FailedTiles, bool Asks);

/// <summary>
/// Decides which pages of the Textures loaded as Assets are in the page cache. While all of them fit the Residency Budget it
/// loads all, coarse levels first. Once they do not, Views note the pages they sample, and those are loaded in place of
/// pages that nothing has sampled for longest; when even they do not fit, each part of a Texture gives up its finest level
/// before any gives up two. Everything but reading and converting a tile happens between Steps or in one.
/// </summary>
public sealed class TextureStreamer
{
    /// <summary>Tiles read at once while frames go on; as they are asked for once a frame, also the most that is uploaded in one.</summary>
    private const int LoadsAtOnce = 16;

    /// <summary>Tiles read at once while a capture waits for them.</summary>
    private const int LoadsWhileWaiting = 64;

    /// <summary>After so many frames without it, what a View sampled last no longer counts.</summary>
    private const int ViewFrames = 300;

    private sealed class Entry(PagedTexture pages, BakedTexture texture, GpuTextureFormat format, Func<string, Task<byte[]>>? read)
    {
        public readonly PagedTexture Pages = pages;
        public readonly BakedTexture Texture = texture;
        public readonly GpuTextureFormat Format = format;
        public readonly Func<string, Task<byte[]>>? Read = read;

        /// <summary>All pages but the tail, coarse levels first.</summary>
        public readonly TexturePage[] All = [.. pages.Pages().Skip(1)];

        /// <summary>The place in the page table of each of <see cref="All"/>, and of the page it lies in one level up: 0, the tail, for the coarsest.</summary>
        public readonly (int Own, int Parent)[] At = [.. pages.Pages().Skip(1).Select(page => (pages.IndexOf(page), pages.IndexOf(pages.ParentOf(page))))];

        /// <summary>By place in the page table: how many wanted levels are finer than a page, or -1 where it is not wanted.</summary>
        public readonly sbyte[] Depth = new sbyte[pages.Count];

        /// <summary>By place in the page table: whether the page is to be held.</summary>
        public readonly bool[] Target = new bool[pages.Count];

        /// <summary>By place in the page table: the last reckoning in which the page was wanted.</summary>
        public readonly int[] LastWanted = new int[pages.Count];
        public readonly HashSet<TextureTile> Underway = [];
        public readonly HashSet<TextureTile> Failed = [];
        public bool Gone;
    }

    private readonly record struct Loaded(Entry Entry, TextureTile Tile, byte[]? Pixels, Exception? Error);

    /// <summary>The bits in which the passes of one View note the pages they sample, one for each word of the Texture Table.</summary>
    private sealed class ViewFeedback
    {
        public IGpuBuffer? Buffer;
        public IReadOnlyList<PlacedPages> Table = [];
        public bool Recorded;
        public Task? Reading;
        public volatile bool DrawnSince;
        public int LastDrawn;
        public uint[] LastBits = [];
        public Dictionary<PagedTexture, uint[]> Sampled = new(ReferenceEqualityComparer.Instance);
    }

    private readonly GpuSession _session;
    private readonly TexturePages _pages;
    private readonly Dictionary<PagedTexture, Entry> _entries = new(ReferenceEqualityComparer.Instance);
    private readonly List<Entry> _order = [];
    private readonly Dictionary<string, ViewFeedback> _views = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Loaded> _loaded = new();
    private readonly ConcurrentQueue<(ViewFeedback View, IReadOnlyList<PlacedPages> Table, uint[]? Bits)> _read = new();
    private readonly List<Task> _loads = [];
    private readonly List<Loaded> _waiting = [];
    // What to tell the log of at the next Tick: between Steps there is none.
    private readonly List<string> _failures = [];
    private readonly List<(Entry Entry, TextureTile Tile)> _queue = [];
    private (Entry Entry, TexturePage Page)[]? _victims;
    private int _firstVictim;
    private bool _mounted;
    private int _next;
    private bool _planned = true;
    private int _reckoning;
    private int _frame;
    private int _wanted;
    private int _resident;
    private ulong _freeableBytes;

    internal TextureStreamer(GpuSession session, TexturePages pages)
    {
        _session = session;
        _pages = pages;
    }

    /// <summary>Called from any thread when a frame would show something new.</summary>
    public Action? OnWorkReady { get; set; }

    /// <summary>Whether Views are to note the pages they sample, as not all fit.</summary>
    public bool Asks { get; private set; }

    /// <summary>Whether pages that fit are still to come.</summary>
    public bool IsLoading => _loads.Count > 0 || !_loaded.IsEmpty || _next < _queue.Count;

    /// <summary>Counts the pages that came or went.</summary>
    public int Changes { get; private set; }

    /// <summary>The bytes of all pages that could give way to others.</summary>
    internal ulong FreeableBytes => _freeableBytes;

    public TextureStreamingStats Stats() => new(
        _order.Sum(static entry => entry.All.Length), _wanted, _resident, _loads.Count + _waiting.Count, _order.Sum(static entry => entry.Failed.Count), Asks);

    /// <summary>How many of its pages the Texture holds and has.</summary>
    public static (int Resident, int Total) PagesOf(PagedTexture texture)
    {
        var pages = texture.Pages().ToArray();
        return (pages.Count(texture.Holds), pages.Length);
    }

    /// <summary>Takes over a Texture that holds its tail, and at once gives it the pages that need no reading and no other to go.</summary>
    internal void Add(PagedTexture pages, BakedTexture texture, GpuTextureFormat format, Func<string, Task<byte[]>>? read)
    {
        var entry = new Entry(pages, texture, format, read);
        _entries.Add(pages, entry);
        _order.Add(entry);
        _planned = false;
        for (var level = pages.PagedLevels - 1; level >= texture.FirstLevel; level--)
        {
            foreach (var tile in TextureTile.Of(pages.Width, pages.Height, level))
            {
                var needed = pages.PagesOf(tile).Count();
                if (!_pages.TryMakeRoom(pages.Cache, needed, evict: null)) return;
                var pixels = Convert(entry, tile, CutOf(entry, tile));
                foreach (var page in pages.PagesOf(tile)) Mount(entry, tile, page, pixels);
            }
        }
    }

    internal void Remove(PagedTexture pages)
    {
        _planned = false;
        if (!_entries.Remove(pages, out var entry)) return;
        entry.Gone = true;
        _order.Remove(entry);
        foreach (var page in entry.All)
        {
            if (!pages.Holds(page)) continue;
            _resident--;
            _freeableBytes -= pages.Cache.SlotBytes;
        }
    }

    /// <summary>Whether to load all of the Texture whether or not a View notes it, as something samples it that Views do not see.</summary>
    public void KeepWhole(PagedTexture pages, bool whole)
    {
        if (pages.KeptWhole == whole) return;
        pages.KeptWhole = whole;
        _planned = false;
    }

    /// <summary>Marks the Residency Budget as changed.</summary>
    internal void Replan() => _planned = false;

    /// <summary>The number of the current frame.</summary>
    internal int Frame => _frame;

    /// <summary>Once a frame, before Views are drawn: takes in what was read, mounts it, and asks for more.</summary>
    public void Tick(ISystemLogger? log = null)
    {
        _frame++;
        Advance(LoadsAtOnce, log);
    }

    /// <summary>
    /// The buffer, all zero, into which the passes of a View note the pages they sample, for a pass that is about to be
    /// recorded; null when all pages fit or what a View noted before is still being read back.
    /// </summary>
    public IGpuBuffer? FeedbackOf(string view, TextureTable table)
    {
        if (!Asks) return null;
        if (!_views.TryGetValue(view, out var feedback)) _views[view] = feedback = new ViewFeedback();
        feedback.LastDrawn = _frame;
        // All Views note in the same frames. Else each would find the other read back in the frame that it asked for, and ask for another one.
        if (feedback.Recorded || _views.Values.Any(static other => other.Reading is not null))
        {
            // Whichever comes second, this or the end of the reading, asks for the frame that notes what is on screen now.
            feedback.DrawnSince = true;
            if (!_read.IsEmpty) OnWorkReady?.Invoke();
            return null;
        }
        var bytes = 4UL * (((ulong)table.Words.Length + 31UL) / 32UL);
        if (feedback.Buffer is null || feedback.Buffer.Size < bytes)
        {
            feedback.Buffer?.Destroy();
            feedback.Buffer?.Dispose();
            feedback.Buffer = _session.CreateBuffer(new GpuBufferDescriptor
            {
                Label = $"icicle.textureFeedback.{view}",
                Size = 2UL * bytes,
                Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopySrc | GpuBufferUsage.CopyDst,
            });
        }
        _session.Device.Queue.WriteBuffer(feedback.Buffer, 0, new byte[bytes]);
        feedback.Table = table.PageTables;
        feedback.Recorded = true;
        feedback.DrawnSince = false;
        return feedback.Buffer;
    }

    /// <summary>After the frame was submitted: starts to read back what its Views noted.</summary>
    public void OnSubmitted()
    {
        foreach (var feedback in _views.Values)
        {
            if (!feedback.Recorded) continue;
            feedback.Recorded = false;
            feedback.Reading = ReadAsync(feedback, feedback.Buffer!, feedback.Table);
        }
    }

    /// <summary>
    /// Waits until everything wanted is held, loading as fast as it can, and returns whether another draw could show more: pages
    /// came or went meanwhile, or a View was drawn, in frame <paramref name="since"/> or later, while pages were still being read back.
    /// <paramref name="between"/> runs what touches the pages between Steps.
    /// </summary>
    internal async Task<bool> SettleAsync(Action<Action> between, int since = 0)
    {
        var before = Changes;
        while (true)
        {
            Task[] pending = [];
            between(() =>
            {
                Advance(LoadsWhileWaiting, log: null);
                pending = [.. _loads, .. _views.Values.Select(static view => view.Reading).OfType<Task>()];
            });
            if (pending.Length == 0) return Changes != before || _views.Values.Any(view => view.DrawnSince && view.LastDrawn >= since);
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    internal void Dispose()
    {
        foreach (var entry in _order) entry.Gone = true;
        foreach (var feedback in _views.Values)
        {
            feedback.Buffer?.Destroy();
            feedback.Buffer?.Dispose();
        }
        _views.Clear();
        _entries.Clear();
        _order.Clear();
        _queue.Clear();
        _waiting.Clear();
    }

    /// <summary>
    /// Takes one page away to make room, of <paramref name="cache"/> if given: first one that is not wanted, longest ago first.
    /// With <paramref name="wanted"/> also one that is, the finest first.
    /// </summary>
    internal bool Evict(PageCache? cache, bool wanted)
    {
        if (!_planned) Plan();
        if (_victims is null || (wanted && _mounted)) _victims = Victims();
        for (var i = _firstVictim; i < _victims.Length; i++)
        {
            var (entry, page) = _victims[i];
            if (!entry.Pages.Holds(page) || entry.Gone)
            {
                if (i == _firstVictim) _firstVictim++;
                continue;
            }
            if (!wanted && entry.Target[entry.Pages.IndexOf(page)]) return false;
            if (cache is not null && entry.Pages.Cache != cache) continue;
            entry.Pages.Cache.Give(entry.Pages.Unmount(page));
            _resident--;
            _freeableBytes -= entry.Pages.Cache.SlotBytes;
            Changes++;
            return true;
        }
        return false;
    }

    // Every page held, in the order in which they go: a page always after the finer ones that lie in it.
    private (Entry Entry, TexturePage Page)[] Victims()
    {
        _firstVictim = 0;
        _mounted = false;
        var pages = new List<(Entry, TexturePage)>(_resident);
        var keys = new List<ulong>(_resident);
        foreach (var entry in _order)
        {
            for (var i = 0; i < entry.All.Length; i++)
            {
                var (page, at) = (entry.All[i], entry.At[i].Own);
                if (!entry.Pages.Holds(page)) continue;
                pages.Add((entry, page));
                keys.Add((entry.Target[at] ? 1UL << 63 : 0UL) | ((ulong)(uint)entry.LastWanted[at] << 16) | ((ulong)(byte)(entry.Depth[at] + 1) << 8) | (uint)page.Level);
            }
        }
        var victims = pages.ToArray();
        Array.Sort(keys.ToArray(), victims);
        return victims;
    }

    private void Advance(int loadsAtOnce, ISystemLogger? log)
    {
        // Those that are done have queued what they read.
        _loads.RemoveAll(static load => load.IsCompleted);
        while (_read.TryDequeue(out var read)) TakeIn(read.View, read.Table, read.Bits);
        while (_loaded.TryDequeue(out var loaded))
        {
            if (loaded.Entry.Gone) continue;
            if (loaded.Error is null)
            {
                _waiting.Add(loaded);
                continue;
            }
            loaded.Entry.Underway.Remove(loaded.Tile);
            loaded.Entry.Failed.Add(loaded.Tile);
            _planned = false;
            _failures.Add($"The part \"{loaded.Tile.ChunkIdOf(loaded.Entry.Texture.Tiles ?? "")}\" of a Texture could not be read, so a coarser one stays: {loaded.Error.Message}");
        }
        if (log is not null)
        {
            foreach (var failure in _failures) log.Error(failure);
            _failures.Clear();
        }
        foreach (var (id, view) in _views)
        {
            if (_frame - view.LastDrawn <= ViewFrames || view.Reading is not null || view.Recorded) continue;
            view.Buffer?.Destroy();
            view.Buffer?.Dispose();
            _views.Remove(id);
            _planned = false;
        }
        if (!_planned) Plan();
        MountWaiting();
        while (_loads.Count < loadsAtOnce && _next < _queue.Count)
        {
            var (entry, tile) = _queue[_next++];
            if (entry.Gone || !entry.Underway.Add(tile)) continue;
            _loads.Add(LoadAsync(entry, tile));
        }
    }

    // Keeps what a View noted, and has the pages reckoned anew if that is not what it noted before.
    private void TakeIn(ViewFeedback view, IReadOnlyList<PlacedPages> table, uint[]? bits)
    {
        view.Reading = null;
        if (bits is null) return;
        view.LastBits = bits;
        var sampled = new Dictionary<PagedTexture, uint[]>(ReferenceEqualityComparer.Instance);
        var same = true;
        foreach (var placed in table)
        {
            if (!_entries.ContainsKey(placed.Texture)) continue;
            uint[]? own = null;
            for (var i = 0; i < placed.Texture.Count; i++)
            {
                var word = placed.First + i;
                if ((bits[word >> 5] >> (word & 31) & 1u) == 0u) continue;
                own ??= new uint[(placed.Texture.Count + 31) / 32];
                own[i >> 5] |= 1u << (i & 31);
            }
            if (own is not null) sampled.Add(placed.Texture, own);
            same &= view.Sampled.GetValueOrDefault(placed.Texture) is { } before ? own is not null && own.AsSpan().SequenceEqual(before) : own is null;
        }
        view.Sampled = sampled;
        if (!same) _planned = false;
    }

    // Reckons which pages are wanted, which of them fit, what to read, and what may go.
    private void Plan()
    {
        _planned = true;
        _reckoning++;
        ulong all = 0;
        foreach (var entry in _order) all += (ulong)entry.All.Length * entry.Pages.Cache.SlotBytes;
        var room = _pages.BytesForStreaming;
        Asks = all > room;

        var byDepth = new List<(Entry Entry, int Page)>[PagedTexture.MostPagedLevels];
        for (var i = 0; i < byDepth.Length; i++) byDepth[i] = [];
        _wanted = 0;
        foreach (var entry in _order)
        {
            var depth = entry.Depth;
            Array.Clear(entry.Target);
            if (!Asks || entry.Pages.KeptWhole)
            {
                Array.Clear(depth);
            }
            else
            {
                Array.Fill(depth, (sbyte)-1);
                foreach (var view in _views.Values)
                {
                    if (!view.Sampled.TryGetValue(entry.Pages, out var bits)) continue;
                    for (var i = 1; i < depth.Length; i++)
                    {
                        if ((bits[i >> 5] >> (i & 31) & 1u) != 0u) depth[i] = 0;
                    }
                }
            }
            for (var i = entry.All.Length - 1; i >= 0; i--)
            {
                var (own, parent) = entry.At[i];
                if (depth[own] >= 0 && parent != 0) depth[parent] = Math.Max(depth[parent], (sbyte)(depth[own] + 1));
            }
            for (var i = 0; i < entry.All.Length; i++)
            {
                var (own, parent) = entry.At[i];
                if (depth[own] < 0) continue;
                if ((parent != 0 && depth[parent] < 0) || (entry.Failed.Count > 0 && entry.Failed.Contains(TextureTile.Of(entry.All[i]))))
                {
                    depth[own] = -1;
                    continue;
                }
                entry.LastWanted[own] = _reckoning;
                byDepth[depth[own]].Add((entry, i));
                _wanted++;
            }
        }

        _queue.Clear();
        _next = 0;
        var queued = new HashSet<(Entry, TextureTile)>();
        var full = false;
        for (var depth = byDepth.Length - 1; depth >= 0 && !full; depth--)
        {
            foreach (var (entry, i) in byDepth[depth])
            {
                full = entry.Pages.Cache.SlotBytes > room;
                if (full) break;
                room -= entry.Pages.Cache.SlotBytes;
                entry.Target[entry.At[i].Own] = true;
                var tile = TextureTile.Of(entry.All[i]);
                if (!entry.Pages.Holds(entry.All[i]) && !entry.Underway.Contains(tile) && queued.Add((entry, tile))) _queue.Add((entry, tile));
            }
        }
        _victims = null;
    }

    // Mounts the tiles whose coarser level is there; the others wait for it.
    private void MountWaiting()
    {
        if (_waiting.Count == 0) return;
        _waiting.RemoveAll(static loaded => loaded.Entry.Gone);
        var kept = new List<Loaded>();
        foreach (var loaded in _waiting.OrderByDescending(static loaded => loaded.Tile.Level))
        {
            var (entry, tile, pixels, _) = loaded;
            var waits = false;
            foreach (var page in entry.Pages.PagesOf(tile))
            {
                if (!entry.Target[entry.Pages.IndexOf(page)] || entry.Pages.Holds(page)) continue;
                if (!entry.Pages.Holds(entry.Pages.ParentOf(page))) waits = true;
                else if (_pages.TryMakeRoom(entry.Pages.Cache, 1, evict: false)) Mount(entry, tile, page, pixels!);
            }
            if (waits) kept.Add(loaded);
            else entry.Underway.Remove(tile);
        }
        _waiting.Clear();
        _waiting.AddRange(kept);
        _pages.SubmitNextLevels();
    }

    private void Mount(Entry entry, TextureTile tile, TexturePage page, byte[] pixels)
    {
        var cache = entry.Pages.Cache;
        var (blockWidth, blockHeight, blockBytes) = entry.Format.BlockFootprint();
        var bytesPerRow = TextureTile.SideOf(tile.PagesIn(entry.Pages.Width, entry.Pages.Height).Across) / (int)blockWidth * (int)blockBytes;
        var (x, y) = (page.X % TextureTile.PagesAcross * PagedTexture.PageSize, page.Y % TextureTile.PagesAcross * PagedTexture.PageSize);
        var slot = cache.Take();
        try
        {
            cache.Write(slot, pixels, y / (int)blockHeight * bytesPerRow + x / (int)blockWidth * (int)blockBytes, bytesPerRow);
        }
        catch
        {
            cache.Give(slot);
            throw;
        }
        entry.Pages.Mount(page, slot);
        _mounted = true;
        _resident++;
        _freeableBytes += cache.SlotBytes;
        Changes++;
    }

    private async Task LoadAsync(Entry entry, TextureTile tile)
    {
        try
        {
            byte[] pixels;
            if (tile.Level >= entry.Texture.FirstLevel)
            {
                pixels = await Task.Run(() => Convert(entry, tile, CutOf(entry, tile))).ConfigureAwait(false);
            }
            else
            {
                var read = entry.Read ?? throw new InvalidOperationException("the Texture has no source to read it from.");
                var stored = await read(tile.ChunkIdOf(entry.Texture.Tiles!)).ConfigureAwait(false);
                pixels = await Task.Run(() => Convert(entry, tile, stored)).ConfigureAwait(false);
            }
            _loaded.Enqueue(new Loaded(entry, tile, pixels, null));
        }
        catch (Exception ex)
        {
            _loaded.Enqueue(new Loaded(entry, tile, null, ex));
        }
        if (!entry.Gone) OnWorkReady?.Invoke();
    }

    private static byte[] CutOf(Entry entry, TextureTile tile) => tile.CutFrom(
        entry.Texture.Levels[tile.Level - entry.Texture.FirstLevel], entry.Pages.Width, entry.Pages.Height, entry.Texture.EffectiveFormat);

    // From the format the tile is stored in to that of the page cache.
    private static byte[] Convert(Entry entry, TextureTile tile, byte[] pixels)
    {
        var from = entry.Texture.EffectiveFormat;
        var (across, down) = tile.PagesIn(entry.Pages.Width, entry.Pages.Height);
        var (width, height) = (TextureTile.SideOf(across), TextureTile.SideOf(down));
        if (pixels.Length != BlockTextureCodec.EncodedByteLength(width, height, from))
            throw new InvalidDataException($"it has {pixels.Length} bytes, not those of {width}x{height} {from.ToWebGpuString()} texels.");
        return BlockTextureCodec.Convert(pixels, width, height, from, entry.Format);
    }

    private async Task ReadAsync(ViewFeedback view, IGpuBuffer buffer, IReadOnlyList<PlacedPages> table)
    {
        uint[]? bits = null;
        try
        {
            bits = MemoryMarshal.Cast<byte, uint>(await _session.ReadBufferAsync(buffer).ConfigureAwait(false)).ToArray();
        }
        catch (Exception)
        {
            // The device is gone; there is nothing to load for any more.
        }
        var news = bits is not null && !bits.AsSpan().SequenceEqual(view.LastBits);
        _read.Enqueue((view, table, bits));
        if (news || view.DrawnSince) OnWorkReady?.Invoke();
    }
}
