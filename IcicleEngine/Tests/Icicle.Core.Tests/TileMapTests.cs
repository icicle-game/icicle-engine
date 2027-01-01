using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class TileMapTests
{
    private static TileMap Small() => new(32, 3, ["Ground", "Above"]);

    [Fact]
    public async Task TileDataLoadsItsDependenciesAfterAProjectRestart()
    {
        var set = new TileSet("game.texture:Assets/Test.png", [new(4, new(0, 0, .5f, 1), true)]);
        var map = new TileMap(32, 8, ["Ground"], "icicle.tileSet:Assets/Test.tileset").Paint(0, new(15, 0, 2, 1), 4);
        var files = new Dictionary<string, string>
        {
            ["Assets/Test.png"] = "texture",
            ["Assets/Test.tileset"] = AssetId.WithAssetId(TomlCodec.Emit(set.ToJson()), "hac6k7xyb3"),
            ["Assets/Test.tilemap"] = AssetId.WithAssetId(TomlCodec.Emit(map.ToJson()), "hac6k7xyb4"),
        };
        for (int i = 0; i < 2; i++)
        {
            var tex = AssetKindDefinition.DefineSync("game.texture", static (raw, _) => raw, extensions: [".png"]);
            var source = MemoryAssetSource.FromText("game.files", files);
            await using var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("game.tiles", register: [tex, source])]));
            await app.StartAsync();
            var assets = app.Assets;
            var handle = assets.Load("icicle.tileMap:Assets/Test.tilemap");
            await assets.SettledAsync();
            app.Step(0);
            Assert.True(assets.GetState(handle) == AssetState.Ready, assets.GetInfo(handle)?.Error);
            var loaded = Assert.IsType<TileMap>(assets.GetData(handle));
            Assert.Equal(4, loaded[0, 16, 0]);
            var tiles = Assert.IsType<TileSet>(assets.GetData(loaded.TileSetHandle));
            Assert.Equal(set.Tiles[4], tiles.Tiles[4]);
            Assert.Equal(AssetState.Ready, assets.GetState(tiles.TextureHandle));
        }
    }

    [Fact]
    public void TileMapRejectsOverlappingFileEntries()
    {
        var doc = Small().Paint(0, new(2, 1, 1, 1), 1).ToJson();
        doc["cells"]!.AsArray().Add((JsonNode)new JsonArray(0, 2, 1, 9));
        Assert.Contains("(0, 2, 1)", Assert.Throws<FormatException>(() => TileMap.Parse(doc)).Message);
    }


    [Fact]
    public void PaintFillEraseAndUndoOnlyReplaceTouchedChunks()
    {
        TileMap blank = Small();
        var map = blank.Paint(0, new(15, 0, 2, 3), 1);
        Assert.Equal(2, map.Chunks.Count);
        Assert.Equal(0, blank[0, 15, 1]);
        Assert.Equal(0, map[1, 16, 1]);
        var filled = map.Fill(0, 0, 0, 7);
        Assert.Equal(7, filled[0, 14, 2]);
        Assert.Equal(1, filled[0, 15, 1]);
        Assert.Equal(0, filled[0, 17, 1]);
        Assert.Same(map.Chunks[new(0, 1, 0)], filled.Chunks[new(0, 1, 0)]);
        Assert.Same(filled, filled.Fill(0, 0, 0, 7));
        var erased = filled.Paint(0, new(16, 0, 1, 3), 0);
        Assert.Single(erased.Chunks);
        Assert.Equal(1, filled[0, 16, 0]);
        var reopened = TileMap.Parse(JsonNode.Parse(erased.ToJson().ToJsonString())!.AsObject());
        Assert.True(JsonNode.DeepEquals(erased.ToJson(), reopened.ToJson()));
        Assert.True(JsonNode.DeepEquals(filled.ToJson(), reopened.Paint(0, new(16, 0, 1, 3), 1).ToJson()));
        Assert.Throws<ArgumentOutOfRangeException>(() => map.Paint(1, new(-1, 0, 1, 1), 5));
    }

    [Fact]
    public void SparseMapClipsTheViewAndRejectsUnboundedFill()
    {
        var map = new TileMap(1_000_000, 1_000_000, ["Ground"])
            .Paint(0, new(15, 8, 2, 1), 2)
            .Paint(0, new(999_999, 999_999, 1, 1), 1);
        Assert.Equal(3, map.Chunks.Count);
        Assert.Single(map.Visible(new(-1, 0, 17, 9)));
        Assert.Empty(map.Visible(new(-100, -100, 1, 1)));
        Assert.Equal(2, map.Visible(new(15, 8, 2, 1)).Count());
        Assert.Single(map.Visible(new(999_999, 999_999, int.MaxValue, 1)));
        Assert.Throws<TileFillLimitException>(() => map.Fill(0, 0, 0, 1, maxCells: 128));
        Assert.Equal(0, map[0, 0, 0]);
    }

    [Fact]
    public void ASceneCannotGiveAnAreaASizeBelowNothing()
    {
        var error = Assert.Throws<SceneError>(() => ValueCodec.DecodeFields(
            TileMapInstance.Definition.Schema, new JsonObject { ["areaSize"] = new JsonArray(4, -1) }, "map", static (_, _) => Entity.None));
        Assert.Contains("must be at least 0", error.Message);
    }

    [Fact]
    public void MissingTilesSurviveRoundTripAndReimportCanChangeCollision()
    {
        var map = Small().Paint(0, new(13, 0, 6, 1), 4).Paint(1, new(15, 1, 1, 1), 8);
        var atlas = new TileSet("Assets/Brick.png", [new(4, new Vector4(0, 0, .5f, 1), Solid: true)]);
        var imported = TileSet.Parse(JsonNode.Parse(atlas.ToJson().ToJsonString())!.AsObject());
        Assert.Equal("Assets/Brick.png", imported.Texture);
        Assert.Equal(new[] { 8 }, map.Missing(imported));
        var blocks = map.Visible(new(0, 0, 32, 3)).SelectMany(chunk => chunk.SolidRuns(imported));
        Assert.Equal([new TileArea(13, 0, 3, 1), new TileArea(16, 0, 3, 1)], blocks.ToArray());
        var changed = new TileSet(atlas.Texture, [new(4, new Vector4(0, 0, 1, 1))]);
        Assert.Empty(map.Chunks.Values.SelectMany(x => x.SolidRuns(changed)));
        Assert.Throws<ArgumentException>(() => new TileSet(atlas.Texture, [new(1, new(0, 0, 2, 1))]));
        Assert.Throws<ArgumentException>(() => new TileSet(atlas.Texture, [new(1, new(0, 0, 1, 1)), new(1, new(0, 0, 1, 1))]));
    }
}
