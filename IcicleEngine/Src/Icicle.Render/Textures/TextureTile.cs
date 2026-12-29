using Icicle.Gpu;

namespace Icicle.Render.Textures;

/// <summary>
/// The piece in which a mip level that a baked <c>wrap</c> Texture leaves out is stored and read: up to 4 by 4 pages with one
/// border around them all, in the format of the Texture.
/// </summary>
public readonly record struct TextureTile(int Level, int X, int Y)
{
    public const int PagesAcross = 4;
    private const int Size = PagesAcross * PagedTexture.PageSize;

    public string ChunkIdOf(string prefix) => $"{prefix}/{Level}-{X}-{Y}.bin";

    public static TextureTile Of(TexturePage page) => new(page.Level, page.X / PagesAcross, page.Y / PagesAcross);

    /// <summary>Levels whose longer side is over so many texels are worth reading apart from the rest.</summary>
    private const int KeptSize = 256;

    /// <summary>
    /// Hands the tiles of the large levels of a baked <c>wrap</c> Texture to <paramref name="emit"/> under chunk ids that begin
    /// with <paramref name="prefix"/>, and returns the Texture with the levels that are left.
    /// </summary>
    public static BakedTexture Split(BakedTexture texture, string prefix, Action<string, byte[]> emit)
    {
        var first = 0;
        while (Math.Max(texture.Width, texture.Height) >> first > KeptSize) first++;
        if (texture.Usage != TextureUsage.Wrap || first == 0) return texture;
        for (var level = 0; level < first; level++)
        {
            foreach (var tile in Of(texture.Width, texture.Height, level))
                emit(tile.ChunkIdOf(prefix), tile.CutFrom(texture.Levels[level], texture.Width, texture.Height, texture.EffectiveFormat));
        }
        return texture with { Levels = [.. texture.Levels.Skip(first)], FirstLevel = first, Tiles = prefix };
    }

    /// <summary>Every tile of <paramref name="level"/> of a Texture of that size.</summary>
    public static IEnumerable<TextureTile> Of(int width, int height, int level)
    {
        for (var y = 0; y * Size < Math.Max(1, height >> level); y++)
        {
            for (var x = 0; x * Size < Math.Max(1, width >> level); x++) yield return new TextureTile(level, x, y);
        }
    }

    /// <summary>How many pages wide and high it is in a Texture of that size.</summary>
    public (int Across, int Down) PagesIn(int width, int height)
    {
        return (Along(width >> Level, X), Along(height >> Level, Y));

        static int Along(int side, int tile) => Math.Clamp(side / PagedTexture.PageSize - tile * PagesAcross, 1, PagesAcross);
    }

    /// <summary>Cuts it out of the pixels of its level.</summary>
    public byte[] CutFrom(ReadOnlySpan<byte> level, int width, int height, GpuTextureFormat format)
    {
        var (across, down) = PagesIn(width, height);
        return Cut(
            level, Math.Max(1, width >> Level), Math.Max(1, height >> Level), format,
            X * Size - PagedTexture.Border, Y * Size - PagedTexture.Border, SideOf(across), SideOf(down));
    }

    /// <summary>Texels along a side that holds that many pages and the border.</summary>
    internal static int SideOf(int pages) => pages * PagedTexture.PageSize + 2 * PagedTexture.Border;

    /// <summary>Copies a rectangle of whole blocks out of an image; past an edge of it the rectangle goes on from the other side.</summary>
    internal static byte[] Cut(ReadOnlySpan<byte> image, int imageWidth, int imageHeight, GpuTextureFormat format, int x, int y, int width, int height)
    {
        var (blockWidth, _, blockBytes) = format.BlockFootprint();
        var (unit, unitBytes) = ((int)blockWidth, (int)blockBytes);
        if (imageWidth < unit || imageHeight < unit) image = RepeatedOverBlock(image, ref imageWidth, ref imageHeight, unit, format);

        var (fromAcross, fromDown) = (imageWidth / unit, imageHeight / unit);
        var (across, down) = (width / unit, height / unit);
        var cut = new byte[across * down * unitBytes];
        for (var row = 0; row < down; row++)
        {
            var fromRow = Wrap(y / unit + row, fromDown) * fromAcross;
            for (var column = 0; column < across;)
            {
                var start = Wrap(x / unit + column, fromAcross);
                var run = Math.Min(across - column, fromAcross - start);
                image.Slice((fromRow + start) * unitBytes, run * unitBytes).CopyTo(cut.AsSpan((row * across + column) * unitBytes));
                column += run;
            }
        }
        return cut;
    }

    private static int Wrap(int value, int count) => ((value % count) + count) % count;

    // A side shorter than a block fills it by repeating, as the Texture does.
    private static byte[] RepeatedOverBlock(ReadOnlySpan<byte> image, ref int width, ref int height, int unit, GpuTextureFormat format)
    {
        var texels = BlockTextureCodec.Decode(image, width, height, format);
        var repeated = Cut(texels, width, height, GpuTextureFormat.Rgba8Unorm, 0, 0, Math.Max(unit, width), Math.Max(unit, height));
        (width, height) = (Math.Max(unit, width), Math.Max(unit, height));
        return BlockTextureCodec.Encode(repeated, width, height, format);
    }
}
