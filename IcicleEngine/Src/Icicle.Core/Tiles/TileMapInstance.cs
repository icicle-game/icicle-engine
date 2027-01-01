using System.Numerics;

namespace Icicle.Core;

/// <summary>
/// Puts a <see cref="TileMap"/> into the World: the lower left corner of its first tile is at the Entity, and a tile is as big as the
/// scale of the Entity says, 1 m by 1 m without one. Painting the map changes what is there.
/// </summary>
[IcicleComponent("icicle.TileMapInstance", Icon = "grid", IconRank = 40, Requires = [typeof(Transform)])]
public partial struct TileMapInstance
{
    /// <summary>The Tile Map that is here. While another one loads, the old tiles stay.</summary>
    [IcicleField(AssetKind = "icicle.tileMap")]
    public AssetHandle Map;

    /// <summary>Whether its tiles are drawn: one Sprite for each, in front of those of the layers below. A tile that the Tile Set does not have is magenta.</summary>
    public bool Drawn = true;

    /// <summary>Whether 2D physics stops at the tiles that are solid in the Tile Set.</summary>
    public bool Solid = true;

    /// <summary>The middle of the part of the map that is there, in tiles from its lower left corner. A game lets it follow the player on a large map.</summary>
    public Vector2 AreaCenter;

    /// <summary>How many tiles wide and high that part is at least: blocks of 16 by 16 tiles come and go as a whole. 0 is all there are in that direction.</summary>
    [IcicleField(Min = 0)]
    public Vector2 AreaSize;

    /// <summary>The cells of <paramref name="map"/> that are to be there.</summary>
    internal readonly TileArea AreaOf(TileMap map)
    {
        var (from, to) = (AreaCenter - AreaSize / 2f, AreaCenter + AreaSize / 2f);
        if (!(float.IsFinite(from.X + from.Y + to.X + to.Y) && AreaSize is { X: >= 0f, Y: >= 0f }))
            throw new InvalidOperationException($"{Definition.Id} has an area of {AreaSize} around {AreaCenter}, which is none.");
        var (left, right) = Cells(AreaSize.X, from.X, to.X, map.Width);
        var (bottom, top) = Cells(AreaSize.Y, from.Y, to.Y, map.Height);
        return new TileArea(left, bottom, right - left, top - bottom);

        static (int From, int To) Cells(float size, float from, float to, int all) =>
            size == 0f ? (0, all) : ((int)Math.Clamp(MathF.Floor(from), 0f, all), (int)Math.Clamp(MathF.Ceiling(to), 0f, all));
    }
}

/// <summary>An Entity that the engine made for some tiles of a <see cref="TileMapInstance"/>: a Sprite or a Collider.</summary>
[IcicleComponent("icicle.TileMapPiece", Derived = true)]
public partial struct TileMapPiece;
