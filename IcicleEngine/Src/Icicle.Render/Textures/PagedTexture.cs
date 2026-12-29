using System.Numerics;
using Icicle.Gpu;

namespace Icicle.Render.Textures;

/// <summary>One page of a <see cref="PagedTexture"/>: a square of <see cref="PagedTexture.PageSize"/> texels of a mip level, or its tail.</summary>
public readonly record struct TexturePage(int Level, int X, int Y);

/// <summary>
/// The page table of one <c>wrap</c> Texture: which slot of the page cache holds each of its pages. Mip levels whose longer
/// side is over <see cref="TailSize"/> texels are cut into pages; the smaller ones share one page, the tail. A page that is not
/// held is stood in for by the nearest coarser one that is, so every entry can be sampled while the tail is there.
/// </summary>
public sealed class PagedTexture
{
    /// <summary>Texels of a mip level along one side of a page.</summary>
    public const int PageSize = 128;

    /// <summary>Texels of the neighbouring pages kept around each page, so that filtering does not see its edge: one compressed block.</summary>
    public const int Border = 4;

    public const int SlotSize = PageSize + 2 * Border;
    public const int TailSize = 64;

    /// <summary>The longest side a Texture can have: its level in a page table entry and its place in the table both fit.</summary>
    public const int MaxSize = 16384;

    /// <summary>How many levels of a Texture of <see cref="MaxSize"/> are cut into pages.</summary>
    internal const int MostPagedLevels = 8;

    /// <summary>Texels from the left of the tail to the column of its smaller levels.</summary>
    internal const int TailColumn = TailSize + 2 * Border;

    /// <summary>The row of each smaller level of the tail in 4x4 blocks, 5 bits each: 0, 10, 16, 20, 23, 26 for 32, 16, 8, 4, 2 and 1 texels.</summary>
    internal const uint TailRows = 0u | (10u << 5) | (16u << 10) | (20u << 15) | (23u << 20) | (26u << 25);

    private readonly int[] _slots;
    private readonly uint[] _words;

    internal PagedTexture(PageCache cache, int width, int height)
    {
        if (!BitOperations.IsPow2(width) || !BitOperations.IsPow2(height) || Math.Max(width, height) > MaxSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width), $"A wrap Texture has sides that are powers of two of at most {MaxSize} texels, not {width}x{height}.");
        }
        Cache = cache;
        Width = width;
        Height = height;
        LevelCount = BitOperations.Log2((uint)Math.Max(width, height)) + 1;
        PagedLevels = Math.Max(0, LevelCount - 1 - BitOperations.Log2(TailSize));
        _words = new uint[1 + FirstOf(PagedLevels)];
        _slots = new int[_words.Length];
        Array.Fill(_slots, -1);
    }

    internal PageCache Cache { get; }

    /// <summary>How many places the table has; finer levels of a Texture that is not square leave some of them unused.</summary>
    internal int Count => _words.Length;
    public int Width { get; }
    public int Height { get; }
    public int LevelCount { get; }

    /// <summary>How many levels, from the finest, are cut into pages; the tail holds the rest.</summary>
    public int PagedLevels { get; }

    /// <summary>The tail first, then a square grid of pages for each level, from the coarsest to the finest.</summary>
    internal ReadOnlySpan<uint> Words => _words;

    /// <summary>All pages load whether or not a View notes them, as something samples the Texture that Views do not see.</summary>
    internal bool KeptWhole { get; set; }

    /// <summary>Counts the changes of <see cref="Words"/>.</summary>
    internal int Revision { get; private set; }

    internal TexturePage Tail => new(PagedLevels, 0, 0);

    /// <summary>Every page there is, coarse levels first.</summary>
    internal IEnumerable<TexturePage> Pages()
    {
        yield return Tail;
        for (var level = PagedLevels - 1; level >= 0; level--)
        {
            for (var y = 0; y < Across(Height, level); y++)
            {
                for (var x = 0; x < Across(Width, level); x++) yield return new TexturePage(level, x, y);
            }
        }
    }

    internal int SlotOf(TexturePage page) => _slots[IndexOf(page)];

    internal bool Holds(TexturePage page) => _slots[IndexOf(page)] >= 0;

    internal IEnumerable<TexturePage> PagesOf(TextureTile tile)
    {
        var (across, down) = tile.PagesIn(Width, Height);
        for (var y = 0; y < down; y++)
        {
            for (var x = 0; x < across; x++)
                yield return new TexturePage(tile.Level, tile.X * TextureTile.PagesAcross + x, tile.Y * TextureTile.PagesAcross + y);
        }
    }

    /// <summary>
    /// The pixels of the tail out of <paramref name="texture"/>, which holds all levels in it: the largest on the left, the
    /// smaller ones in a column beside it, each with a border.
    /// </summary>
    internal byte[] TailOf(BakedTexture texture)
    {
        var format = texture.EffectiveFormat;
        var (blockWidth, _, blockBytes) = format.BlockFootprint();
        var (unit, unitBytes) = ((int)blockWidth, (int)blockBytes);
        var across = SlotSize / unit;
        var slot = new byte[across * across * unitBytes];
        for (var level = PagedLevels; level < LevelCount; level++)
        {
            var index = level - PagedLevels;
            var (x, y) = index == 0 ? (0, 0) : (TailColumn, (int)((TailRows >> (5 * (index - 1))) & 31u) * 4);
            var side = Math.Max(Border, TailSize >> index) + 2 * Border;
            var cell = TextureTile.Cut(
                texture.Levels[level - texture.FirstLevel], Math.Max(1, Width >> level), Math.Max(1, Height >> level), format, -Border, -Border, side, side);
            var rowBytes = side / unit * unitBytes;
            for (var row = 0; row < side / unit; row++)
                cell.AsSpan(row * rowBytes, rowBytes).CopyTo(slot.AsSpan(((y / unit + row) * across + x / unit) * unitBytes));
        }
        return slot;
    }

    /// <summary>Points the page, and the finer ones it stands in for, at <paramref name="slot"/>.</summary>
    internal void Mount(TexturePage page, int slot)
    {
        _slots[IndexOf(page)] = slot;
        Show(page, Cache.WordOf(slot, page.Level));
        Revision++;
    }

    /// <summary>Lets the next coarser page stand in for <paramref name="page"/>, and returns the slot it had.</summary>
    internal int Unmount(TexturePage page)
    {
        var index = IndexOf(page);
        var slot = _slots[index];
        _slots[index] = -1;
        if (page.Level < PagedLevels) Show(page, _words[IndexOf(ParentOf(page))]);
        Revision++;
        return slot;
    }

    internal TexturePage ParentOf(TexturePage page) =>
        page.Level + 1 >= PagedLevels ? Tail : new TexturePage(page.Level + 1, page.X >> 1, page.Y >> 1);

    internal IEnumerable<TexturePage> ChildrenOf(TexturePage page)
    {
        if (page.Level == 0) yield break;
        var level = page.Level - 1;
        var (right, bottom) = (Across(Width, level), Across(Height, level));
        if (page.Level == PagedLevels)
        {
            yield return new TexturePage(level, 0, 0);
            yield break;
        }
        for (var y = 2 * page.Y; y < Math.Min(bottom, 2 * page.Y + 2); y++)
        {
            for (var x = 2 * page.X; x < Math.Min(right, 2 * page.X + 2); x++) yield return new TexturePage(level, x, y);
        }
    }

    internal int IndexOf(TexturePage page)
    {
        if (page.Level >= PagedLevels) return 0;
        var coarser = PagedLevels - 1 - page.Level;
        return 1 + FirstOf(coarser) + (page.Y << coarser) + page.X;
    }

    private static int Across(int side, int level) => Math.Max(1, (side >> level) / PageSize);

    // 1 + 4 + 16 + ...: the pages of that many levels, from the coarsest.
    private static int FirstOf(int levels) => 0x55555555 & ((1 << (2 * levels)) - 1);

    private void Show(TexturePage page, uint word)
    {
        _words[IndexOf(page)] = word;
        foreach (var child in ChildrenOf(page))
        {
            if (_slots[IndexOf(child)] < 0) Show(child, word);
        }
    }
}
