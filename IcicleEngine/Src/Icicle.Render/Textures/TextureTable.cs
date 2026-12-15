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

/// <summary>Where a texture's pixels live and how shaders sample them.</summary>
public sealed record TextureTableEntry(
    int Group,
    int Layer,
    SamplerKind Sampler,
    UvRect? Rect = null,
    (float Width, float Height)? Size = null);

/// <summary>Resolves string texture references into stable <c>u32</c> texture handles.</summary>
public interface ITextureHandleResolver
{
    uint HandleOf(string reference);
}

/// <summary>
/// GPU table indexed by stable Texture Handle (allocated from 1; handle 0 means no texture/white).
/// Each slot occupies 32 bytes (2 <c>vec4u</c>): <c>(group, layer, samplerIdx, 0)</c> and <c>bitcast&lt;vec4u&gt;(rect)</c>.
/// </summary>
public sealed class TextureTable : ITextureHandleResolver, IDisposable
{
    public const int RowsPerEntry = 2;
    public const int WordsPerEntry = 4 * RowsPerEntry;
    public const int BytesPerEntry = WordsPerEntry * 4;

    private readonly Dictionary<string, uint> _handles = new(StringComparer.Ordinal);
    private readonly List<TextureTableEntry?> _entries = [null];
    private TextureTableEntry? _unplaced;
    private uint[] _words = new uint[WordsPerEntry];
    private bool _dirty = true;
    private IGpuBuffer? _buffer;

    public TextureTable(TextureTableEntry? unplaced = null)
    {
        _unplaced = unplaced;
    }

    public int Count => _handles.Count;

    /// <summary>Monotonic counter incremented whenever the GPU table is rewritten.</summary>
    public int Revision { get; private set; }

    /// <summary>Raw CPU table words (8 u32 per slot, including slot 0).</summary>
    public ReadOnlySpan<uint> Words => _words;

    /// <summary>Returns the texture's stable handle (starting at 1), allocating on first use.</summary>
    public uint HandleOf(string reference)
    {
        if (!_handles.TryGetValue(reference, out var handle))
        {
            handle = (uint)(_handles.Count + 1);
            _handles[reference] = handle;
            Array.Resize(ref _words, WordsPerEntry * ((int)handle + 1));
            _entries.Add(null);
            _dirty = true;
            if (_unplaced is not null) Place(reference, _unplaced);
        }
        return handle;
    }

    /// <summary>Points <paramref name="reference"/>'s handle at <paramref name="entry"/>.</summary>
    public void Place(string reference, TextureTableEntry entry)
    {
        var rect = entry.Rect ?? UvRect.WholePage;
        var handle = HandleOf(reference);
        ReadOnlySpan<uint> words =
        [
            (uint)entry.Group,
            (uint)entry.Layer,
            (uint)entry.Sampler,
            0u,
            BitConverter.SingleToUInt32Bits(rect.X),
            BitConverter.SingleToUInt32Bits(rect.Y),
            BitConverter.SingleToUInt32Bits(rect.Width),
            BitConverter.SingleToUInt32Bits(rect.Height),
        ];
        _entries[(int)handle] = entry;
        var slot = _words.AsSpan(WordsPerEntry * (int)handle, WordsPerEntry);
        if (slot.SequenceEqual(words)) return;
        words.CopyTo(slot);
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

    /// <summary>The entry <paramref name="handle"/> points at, kept current across <see cref="Move"/>.</summary>
    internal TextureTableEntry? EntryOf(uint handle) => _entries[(int)handle];

    /// <summary>Physical size in meters (<c>sourceSize / pixelsPerUnit</c>), or <c>(0, 0)</c> when unset.</summary>
    public (float Width, float Height) SizeOf(uint handle) =>
        handle < (uint)_entries.Count ? (_entries[(int)handle]?.Size ?? (0f, 0f)) : (0f, 0f);

    /// <summary>Uploads changed entries to the GPU; returns the live buffer.</summary>
    public IGpuBuffer Upload(GpuSession session)
    {
        if (_dirty || _buffer is null)
        {
            _buffer = StorageWords.Upload(session, "icicle.textures", _buffer, _words);
            _dirty = false;
            Revision++;
        }
        return _buffer;
    }

    public void Dispose()
    {
        if (_buffer is not null)
        {
            _buffer.Destroy();
            _buffer.Dispose();
        }
        _buffer = null;
    }
}
