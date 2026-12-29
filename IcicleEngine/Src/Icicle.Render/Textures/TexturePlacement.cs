namespace Icicle.Render.Textures;

/// <summary>Unbudgeted solid Texture a released Texture Table key falls back to.</summary>
public enum TexturePlaceholder
{
    White,
    Magenta,
}

/// <summary>Outcome of <see cref="TexturePlacement.Replace"/>; <paramref name="Reason"/> says why a Texture was refused.</summary>
public readonly record struct TexturePlacementResult(bool Placed, string? Reason = null);

/// <summary>
/// One Texture Table key and the Texture Page entry placed under it. <see cref="Replace"/> places the new Texture before it
/// frees the old one, and leaves the old one placed when placing the new one throws. <see cref="Release"/> frees the
/// entry at most once and points the key at a placeholder; it changes nothing once the pages' GPU Session has ended.
/// An atlas entry moves when its group is repacked: the owner forwards those moves to <see cref="Moved"/>.
/// </summary>
public sealed class TexturePlacement(TexturePages pages, TextureTable table, string key)
{
    private TextureTableEntry? _entry;

    /// <summary>The placed Texture if it is one cut into pages.</summary>
    public PagedTexture? Paged => _entry?.Pages;

    /// <summary>The Texture Table key; when its asset is renamed, the owner moves it so the old key is left to whoever holds it now.</summary>
    public string Key { get; internal set; } = key;

    /// <summary>The key's Texture Handle while a Texture is placed; 0 otherwise.</summary>
    public uint Handle { get; private set; }

    /// <summary>
    /// Places <paramref name="texture"/> under the key, then frees the Texture placed before. When the Texture Pages refuse
    /// it (Residency Budget, device layer limit) the old Texture is freed to make room and the placement retried. A refusal
    /// that remains is returned with its reason rather than thrown. With <paramref name="read"/> the Texture is streamed
    /// (<see cref="TexturePages.AddStreamed"/>).
    /// </summary>
    public TexturePlacementResult Replace(BakedTexture texture, Func<string, Task<byte[]>>? read = null)
    {
        TextureTableEntry next;
        while (true)
        {
            try
            {
                next = read is null ? pages.Add(texture) : pages.AddStreamed(texture, read);
                break;
            }
            catch (ArgumentOutOfRangeException ex)
            {
                if (_entry is null) return new TexturePlacementResult(false, ex.Message);
                Release(TexturePlaceholder.White);
            }
        }
        try
        {
            table.Place(Key, next);
        }
        catch
        {
            pages.Remove(next);
            throw;
        }
        var old = _entry;
        _entry = next;
        Handle = table.HandleOf(Key);
        if (old is not null) pages.Remove(old);
        return new TexturePlacementResult(true);
    }

    /// <summary>
    /// Frees the placed Texture, if any, and points the key at <paramref name="placeholder"/>. Throws, changing nothing,
    /// when the placeholder cannot be made.
    /// </summary>
    public void Release(TexturePlaceholder placeholder)
    {
        if (!pages.IsLive)
        {
            _entry = null;
            Handle = 0u;
            return;
        }
        var fallback = placeholder == TexturePlaceholder.Magenta ? pages.Magenta : pages.White;
        var entry = _entry;
        _entry = null;
        Handle = 0u;
        if (entry is not null) pages.Remove(entry);
        table.Place(Key, fallback);
    }

    /// <summary>Follows the placed entry when a repack of its atlas moved it.</summary>
    internal void Moved(IReadOnlyDictionary<TextureTableEntry, TextureTableEntry> moves)
    {
        if (_entry is not null && moves.TryGetValue(_entry, out var to)) _entry = to;
    }
}
