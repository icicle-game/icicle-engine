namespace Icicle.Render.Textures;

/// <summary>Unbudgeted solid Texture a released Texture Table key falls back to.</summary>
public enum TexturePlaceholder
{
    White,
    Magenta,
}

/// <summary>Outcome of <see cref="TexturePlacement.Replace"/>; <paramref name="Reason"/> says why a Texture was placed a Size Tier lower or refused.</summary>
public readonly record struct TexturePlacementResult(bool Placed, int Width, string? Reason);

/// <summary>
/// One Texture Table key and the Texture Page entry placed under it. <see cref="Replace"/> places the new Texture before it
/// frees the old one, and leaves the old one placed when placing the new one throws. <see cref="Release"/> frees the
/// entry at most once and points the key at a placeholder; it changes nothing once the pages' GPU Session has ended.
/// An atlas entry moves when its group is repacked: the owner forwards those moves to <see cref="Moved"/>.
/// </summary>
public sealed class TexturePlacement(TexturePages pages, TextureTable table, string key)
{
    private TextureTableEntry? _entry;

    /// <summary>The Texture Table key; when its asset is renamed, the owner moves it so the old key is left to whoever holds it now.</summary>
    public string Key { get; internal set; } = key;

    /// <summary>The key's Texture Handle while a Texture is placed; 0 otherwise.</summary>
    public uint Handle { get; private set; }

    /// <summary>
    /// Places <paramref name="texture"/> under the key, then frees the Texture placed before. When the Texture Page Group
    /// refuses it (Residency Budget, Size Tier, device layer limit) the old Texture is freed to make room and the
    /// placement retried. With <paramref name="downgrade"/> a refused <c>wrap</c> Texture then drops its top mip, one
    /// Size Tier at a time, and <see cref="TexturePlacementResult.Reason"/> keeps the first refusal. A refusal that
    /// remains is returned with its last reason rather than thrown.
    /// </summary>
    public TexturePlacementResult Replace(BakedTexture texture, bool downgrade = false)
    {
        var candidate = texture;
        string? firstReason = null;
        TextureTableEntry next;
        while (true)
        {
            try
            {
                next = pages.Add(candidate);
                break;
            }
            catch (ArgumentOutOfRangeException ex)
            {
                if (_entry is not null)
                {
                    Release(TexturePlaceholder.White);
                    continue;
                }
                firstReason ??= ex.Message;
                if (!downgrade || candidate.Usage != TextureUsage.Wrap || candidate.Levels.Count < 2)
                    return new TexturePlacementResult(false, candidate.Width, ex.Message);
                candidate = candidate with
                {
                    Width = Math.Max(1, candidate.Width >> 1),
                    Height = Math.Max(1, candidate.Height >> 1),
                    Levels = candidate.Levels.Skip(1).ToArray(),
                };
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
        return new TexturePlacementResult(true, candidate.Width, firstReason);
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
