using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Gpu;

namespace Icicle.Render.Textures;

/// <summary>Built-in filter x address samplers indexed by <see cref="TextureTable"/>.</summary>
public enum SamplerKind
{
    LinearRepeat = 0,
    LinearClamp = 1,
    NearestRepeat = 2,
    NearestClamp = 3,
}

public static class SamplerKindExtensions
{
    public static readonly SamplerKind[] All =
    [
        SamplerKind.LinearRepeat,
        SamplerKind.LinearClamp,
        SamplerKind.NearestRepeat,
        SamplerKind.NearestClamp,
    ];

    public static string ToWireName(this SamplerKind kind) => kind switch
    {
        SamplerKind.LinearRepeat => "linear-repeat",
        SamplerKind.LinearClamp => "linear-clamp",
        SamplerKind.NearestRepeat => "nearest-repeat",
        SamplerKind.NearestClamp => "nearest-clamp",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string ToWgslName(this SamplerKind kind) => kind switch
    {
        SamplerKind.LinearRepeat => "linear_repeat",
        SamplerKind.LinearClamp => "linear_clamp",
        SamplerKind.NearestRepeat => "nearest_repeat",
        SamplerKind.NearestClamp => "nearest_clamp",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static SamplerKind Parse(string value) => value switch
    {
        "linear-repeat" => SamplerKind.LinearRepeat,
        "linear-clamp" => SamplerKind.LinearClamp,
        "nearest-repeat" => SamplerKind.NearestRepeat,
        "nearest-clamp" => SamplerKind.NearestClamp,
        _ => throw new InvalidDataException($"Unknown sampler kind \"{value}\"."),
    };

    public static bool IsNearest(this SamplerKind kind) =>
        kind is SamplerKind.NearestRepeat or SamplerKind.NearestClamp;

    public static bool IsRepeat(this SamplerKind kind) =>
        kind is SamplerKind.LinearRepeat or SamplerKind.NearestRepeat;
}

/// <summary>Region of a texture page in normalized UV units (top-left origin).</summary>
public readonly record struct UvRect(float X, float Y, float Width, float Height)
{
    public static readonly UvRect WholePage = new(0f, 0f, 1f, 1f);
}

/// <summary>Where a texture's pixels live and how shaders sample them: a region of a layer, or the <paramref name="Pages"/> of a <c>wrap</c> Texture.</summary>
public sealed record TextureTableEntry(
    int Group,
    int Layer,
    SamplerKind Sampler,
    UvRect? Rect = null,
    (float Width, float Height)? Size = null,
    PagedTexture? Pages = null);

/// <summary>Resolves string texture references into stable <c>u32</c> texture handles.</summary>
public interface ITextureHandleResolver
{
    uint HandleOf(string reference);
}

/// <summary>Where in the table the page table of a <c>wrap</c> Texture begins.</summary>
internal sealed class PlacedPages(PagedTexture texture, int first)
{
    public readonly PagedTexture Texture = texture;
    public readonly int First = first;
    public int Revision = -1;
}

/// <summary>
/// GPU table indexed by stable Texture Handle (allocated from 1; handle 0 means no texture/white).
/// Each slot occupies 32 bytes (2 <c>vec4u</c>): <c>(group, layer, samplerIdx, 0)</c> and <c>bitcast&lt;vec4u&gt;(rect)</c>, or for a
/// Texture cut into pages <c>(group, first word of its page table, samplerIdx, paged levels | (levels - 1) &lt;&lt; 8 | log2 of its
/// width &lt;&lt; 16 | log2 of its height &lt;&lt; 24)</c> and an unused row.
/// The page tables follow the slots.
/// </summary>
public sealed class TextureTable : ITextureHandleResolver, IDisposable
{
    public const int RowsPerEntry = 2;
    public const int WordsPerEntry = 4 * RowsPerEntry;
    public const int BytesPerEntry = WordsPerEntry * 4;

    // Room for so much that the table does not grow twice in a frame.
    private const ulong LeastBytes = 64 << 10;

    private readonly Dictionary<string, uint> _handles = new(StringComparer.Ordinal);
    private readonly List<TextureTableEntry?> _entries = [null];
    private List<PlacedPages> _pages = [];
    private TextureTableEntry? _unplaced;
    private uint[] _words = new uint[WordsPerEntry];
    private bool _dirty = true;
    private bool _uploaded;
    private IGpuBuffer? _buffer;
    private IGpuBuffer? _outgrown;

    public TextureTable(TextureTableEntry? unplaced = null)
    {
        _unplaced = unplaced;
    }

    public int Count => _handles.Count;

    /// <summary>Monotonic counter incremented whenever an entry of the GPU table changed; pages that come and go do not count.</summary>
    public int Revision { get; private set; }

    /// <summary>Monotonic counter incremented whenever pages came or went of Textures that are kept whole, as those with holes are.</summary>
    internal int WholeRevision { get; private set; }

    /// <summary>Raw CPU table words: 8 u32 per slot, including slot 0, then the page tables.</summary>
    public ReadOnlySpan<uint> Words
    {
        get
        {
            Lay();
            return _words;
        }
    }

    /// <summary>The page tables by where they begin, as laid out until the next entry changes.</summary>
    internal IReadOnlyList<PlacedPages> PageTables
    {
        get
        {
            Lay();
            return _pages;
        }
    }

    /// <summary>Returns the texture's stable handle (starting at 1), allocating on first use.</summary>
    public uint HandleOf(string reference)
    {
        if (!_handles.TryGetValue(reference, out var handle))
        {
            handle = (uint)(_handles.Count + 1);
            _handles[reference] = handle;
            _entries.Add(null);
            _dirty = true;
            if (_unplaced is not null) Place(reference, _unplaced);
        }
        return handle;
    }

    /// <summary>Points <paramref name="reference"/>'s handle at <paramref name="entry"/>.</summary>
    public void Place(string reference, TextureTableEntry entry)
    {
        var handle = (int)HandleOf(reference);
        if (entry == _entries[handle]) return;
        _entries[handle] = entry;
        _dirty = true;
    }

    /// <summary>Updates every handle pointing to a key in <paramref name="moves"/> (and the unplaced fallback).</summary>
    public void Move(IReadOnlyDictionary<TextureTableEntry, TextureTableEntry> moves)
    {
        if (_unplaced is not null && moves.TryGetValue(_unplaced, out var movedUnplaced))
            _unplaced = movedUnplaced;
        foreach (var (reference, handle) in _handles)
        {
            var current = _entries[(int)handle];
            if (current is not null && moves.TryGetValue(current, out var to))
                Place(reference, to);
        }
    }

    /// <summary>Physical size in meters (<c>sourceSize / pixelsPerUnit</c>), or <c>(0, 0)</c> when unset.</summary>
    public (float Width, float Height) SizeOf(uint handle) =>
        handle < (uint)_entries.Count ? (_entries[(int)handle]?.Size ?? (0f, 0f)) : (0f, 0f);

    /// <summary>Uploads what changed to the GPU: all of it after an entry did, else the page tables of which pages came or went. Returns the live buffer.</summary>
    public IGpuBuffer Upload(GpuSession session)
    {
        Lay();
        if (!_uploaded || _buffer is null)
        {
            foreach (var placed in _pages) Copy(placed);
            var bytes = MemoryMarshal.AsBytes(_words.AsSpan());
            if (_buffer is null || _buffer.Size < (ulong)bytes.Length)
            {
                // A pass set up earlier in the frame may still read the old buffer, so it goes when the next one is outgrown.
                Free(ref _outgrown);
                _outgrown = _buffer;
                _buffer = session.CreateBuffer(new GpuBufferDescriptor
                {
                    Label = "icicle.textures",
                    Size = Math.Max(LeastBytes, 2UL * (ulong)bytes.Length),
                    Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
                });
            }
            session.Device.Queue.WriteBuffer(_buffer, 0, bytes);
            _uploaded = true;
            Revision++;
            return _buffer;
        }
        foreach (var placed in _pages)
        {
            if (placed.Revision == placed.Texture.Revision) continue;
            Copy(placed);
            if (placed.Texture.KeptWhole) WholeRevision++;
            session.Device.Queue.WriteBuffer(_buffer, 4UL * (ulong)placed.First, MemoryMarshal.AsBytes(placed.Texture.Words));
        }
        return _buffer;
    }

    // Writes every slot, and gives each paged Texture its place behind them.
    private void Lay()
    {
        if (!_dirty) return;
        _dirty = false;
        _uploaded = false;
        _pages = [];
        var first = WordsPerEntry * _entries.Count;
        var seen = new Dictionary<PagedTexture, int>(ReferenceEqualityComparer.Instance);
        foreach (var entry in _entries)
        {
            if (entry?.Pages is not { } texture || !seen.TryAdd(texture, first)) continue;
            _pages.Add(new PlacedPages(texture, first));
            first += texture.Words.Length;
        }
        Array.Resize(ref _words, (first + 3) & ~3);
        for (var handle = 0; handle < _entries.Count; handle++)
        {
            var slot = _words.AsSpan(WordsPerEntry * handle, WordsPerEntry);
            slot.Clear();
            if (_entries[handle] is not { } entry) continue;
            slot[0] = (uint)entry.Group;
            slot[1] = (uint)entry.Layer;
            slot[2] = (uint)entry.Sampler;
            if (entry.Pages is { } texture)
            {
                slot[1] = (uint)seen[texture];
                slot[3] = (uint)(texture.PagedLevels | ((texture.LevelCount - 1) << 8)
                    | (BitOperations.Log2((uint)texture.Width) << 16) | (BitOperations.Log2((uint)texture.Height) << 24));
                continue;
            }
            var rect = entry.Rect ?? UvRect.WholePage;
            MemoryMarshal.Cast<float, uint>([rect.X, rect.Y, rect.Width, rect.Height]).CopyTo(slot[4..]);
        }
        foreach (var placed in _pages) Copy(placed);
    }

    private void Copy(PlacedPages placed)
    {
        placed.Texture.Words.CopyTo(_words.AsSpan(placed.First));
        placed.Revision = placed.Texture.Revision;
    }

    public void Dispose()
    {
        Free(ref _buffer);
        Free(ref _outgrown);
    }

    private static void Free(ref IGpuBuffer? buffer)
    {
        buffer?.Destroy();
        buffer?.Dispose();
        buffer = null;
    }
}
