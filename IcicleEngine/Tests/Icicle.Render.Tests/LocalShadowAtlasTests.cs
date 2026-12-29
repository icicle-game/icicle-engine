using System.Numerics;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Tests;

public sealed class LocalShadowAtlasTests
{
    private const int AtlasSize = 2048;

    private static LocalShadowCaster Spot(int tileBase, Vector3 position, Vector3 direction, float range, float outerAngle) =>
        new(new(LightingComponents.KindSpot, position, direction, range, outerAngle, 0.002f), tileBase, 1);

    private static LocalShadowCaster Point(int tileBase, Vector3 position, float range) =>
        new(new(LightingComponents.KindPoint, position, Vector3.Zero, range, 0f, 0.002f), tileBase, 6);

    private static (int TileCount, float[] Uniforms, List<LocalShadowAtlas.Tile> Tiles) Layout(params LocalShadowCaster[] casters)
    {
        var uniforms = new float[LocalShadowAtlas.UniformBytes / 4];
        var tiles = new List<LocalShadowAtlas.Tile>();
        var count = LocalShadowAtlas.Layout(casters, AtlasSize, 1, uniforms, tiles);
        return (count, uniforms, tiles);
    }

    [Fact]
    public void Allocate_GivesPointLightsSixTilesAndSpotLightsOne_AndSkipsALightThatNoLongerFits()
    {
        var spotPos = new Vector3(0f, 3f, 2f);
        var requests = new List<LocalShadowAtlas.Request>();
        for (var i = 0; i < 11; i++)
            requests.Add(new(i, new(LightingComponents.KindPoint, new Vector3(i, 2f, 0f), Vector3.Zero, 8f, 0f, 0.002f)));
        requests.Add(new(11, new(LightingComponents.KindSpot, spotPos, -Vector3.UnitY, 15f, 0.6f, 0.003f)));
        requests.Add(new(12, new(LightingComponents.KindDirectional, Vector3.Zero, Vector3.UnitY, 0f, 0f, 0.002f)));
        var slots = new uint[14];

        var casters = LocalShadowAtlas.Allocate(requests.ToArray(), slots);

        // Ten PointLights take tiles 0..59; the eleventh would end at tile 66 and gets none, the SpotLight after it takes tile 60.
        Assert.Equal([1u, 7u, 13u, 19u, 25u, 31u, 37u, 43u, 49u, 55u, 0u, 61u, 0u, 0u], slots);
        Assert.Equal(11, casters.Count);
        Assert.Equal(new LocalShadowCaster(new(LightingComponents.KindPoint, new Vector3(9f, 2f, 0f), Vector3.Zero, 8f, 0f, 0.002f), 54, 6), casters[9]);
        Assert.Equal(new LocalShadowCaster(new(LightingComponents.KindSpot, spotPos, -Vector3.UnitY, 15f, 0.6f, 0.003f), 60, 1), casters[10]);
    }

    [Fact]
    public void Layout_WritesTheHeaderAndEachTileRectIntoTheUniformBlock()
    {
        Assert.Equal(64, LocalShadowAtlas.MaxTiles);
        // WGSL LocalShadowUniforms: info vec4f, then 64 x (clip_from_world mat4x4f + atlas_rect vec4f + depth_shift, softness and padding).
        Assert.Equal(16 + 64 * 96, LocalShadowAtlas.UniformBytes);

        var (count, uniforms, tiles) = Layout(
            Point(0, new Vector3(1f, 2f, 3f), 10f),
            Spot(6, new Vector3(0f, 5f, 0f), -Vector3.UnitY, 15f, 0.6f));

        // 7 tiles need a 4x4 grid of 512 px tiles.
        Assert.Equal(7, count);
        Assert.Equal([7f, 1f / 2048f, 1f, 1f / 512f], uniforms[..4]);
        Assert.Equal(7, tiles.Count);
        var spot = tiles[6];
        Assert.Equal((6, 1, 1024u, 512u, 512u), (spot.Index, spot.Caster, spot.X, spot.Y, spot.Size));
        Assert.Equal(spot.ClipFromWorld, uniforms[148..164]);
        Assert.Equal([0.5f, 0.25f, 0.25f, 0.25f], uniforms[164..168]);
        // Its near plane is 7.5 cm from it. It is not a soft light.
        Assert.Equal([0.075f / 14.925f, 0f], uniforms[168..170]);
        Assert.All(uniforms[170..], static f => Assert.Equal(0f, f));
    }

    [Fact]
    public void Layout_WithoutCasterTiles_UsesNoAtlas()
    {
        Assert.Equal(0, Layout().TileCount);
    }

    [Theory]
    [InlineData(1, 1024u)]
    [InlineData(4, 1024u)]
    [InlineData(5, 512u)]
    [InlineData(16, 512u)]
    [InlineData(17, 256u)]
    [InlineData(64, 256u)]
    public void Layout_SizesTheSquareGridToTheTileCount(int tileCount, uint tilePx)
    {
        var casters = Enumerable.Range(0, tileCount)
            .Select(static i => Spot(i, new Vector3(i, 5f, 0f), -Vector3.UnitY, 15f, 0.6f))
            .ToArray();

        var (count, _, tiles) = Layout(casters);

        Assert.Equal(tileCount, count);
        Assert.Equal(tileCount, tiles.Count);
        Assert.All(tiles, t => Assert.Equal(tilePx, t.Size));
    }

    [Fact]
    public void Layout_SpotLightTile_IsAReversedZPerspectiveDownTheLight()
    {
        var position = new Vector3(0f, 5f, 0f);
        var direction = -Vector3.UnitY;
        const float range = 15f;
        var near = Math.Clamp(range * 0.005f, 0.02f, 0.25f);

        var m = Layout(Spot(0, position, direction, range, 0.6f)).Tiles[0].ClipFromWorld;

        var ndcNear = ViewMath.Project(m, position + direction * near);
        var ndcFar = ViewMath.Project(m, position + direction * range);
        Assert.Equal(0f, ndcNear.X, 4);
        Assert.Equal(0f, ndcNear.Y, 4);
        Assert.Equal(1f, ndcNear.Z, 4);
        Assert.Equal(0f, ndcFar.X, 4);
        Assert.Equal(0f, ndcFar.Y, 4);
        Assert.Equal(0f, ndcFar.Z, 4);
    }

    [Fact]
    public void Layout_PointLightTiles_AreSixReversedZCubeFacesWithAOneTexelBorder()
    {
        Vector3[] faceAxes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        var position = new Vector3(2f, 3f, -1f);
        const float range = 10f;
        var near = Math.Clamp(range * 0.005f, 0.02f, 0.25f);

        // Six tiles on a 2048 atlas are 512 px each.
        var tiles = Layout(Point(0, position, range)).Tiles;

        Assert.Equal(6, tiles.Count);
        for (var face = 0; face < 6; face++)
        {
            Assert.Equal(512u, tiles[face].Size);
            var m = tiles[face].ClipFromWorld;
            var pNear = ViewMath.Project(m, position + faceAxes[face] * near);
            var pFar = ViewMath.Project(m, position + faceAxes[face] * range);
            Assert.Equal(0f, pNear.X, 4);
            Assert.Equal(0f, pNear.Y, 4);
            Assert.Equal(1f, pNear.Z, 4);
            Assert.Equal(0f, pFar.Z, 4);

            // A 45-degree edge toward an orthogonal axis stays strictly inside |ndc| < 1 thanks to the border.
            var ortho = face < 2 ? Vector3.UnitY : Vector3.UnitX;
            var edge = ViewMath.Project(m, position + (faceAxes[face] + ortho) * 2f);
            Assert.True(MathF.Abs(edge.X) < 1f && MathF.Abs(edge.Y) < 1f,
                $"Face {face} 45-degree edge must sit inside [-1, 1], got ({edge.X}, {edge.Y}).");
        }
    }
}
