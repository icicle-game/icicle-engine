using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class AssetBoundaryTests
{
    [Fact]
    public void AssetIndexRecallRejectsTraversalRootedAndBackslashPaths()
    {
        var index = new AssetIndex();
        const string json = """
            {
              "ab12cd34ef": "assets/valid.scene",
              "ab12cd34e1": "../escape.scene",
              "ab12cd34e2": "assets/../../escape.scene",
              "ab12cd34e3": "/etc/passwd",
              "ab12cd34e4": "C:/Windows/win.ini",
              "ab12cd34e5": "assets\\win.scene"
            }
            """;

        index.Recall(json);

        Assert.Equal("assets/valid.scene", index.LastPathOf("ab12cd34ef"));
        Assert.Null(index.LastPathOf("ab12cd34e1"));
        Assert.Null(index.LastPathOf("ab12cd34e2"));
        Assert.Null(index.LastPathOf("ab12cd34e3"));
        Assert.Null(index.LastPathOf("ab12cd34e4"));
        Assert.Null(index.LastPathOf("ab12cd34e5"));
    }

    [Theory]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{"../escape.scene":"abc.bin"},"ids":{}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{"/etc/passwd":"abc.bin"},"ids":{}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{"assets\\a.scene":"abc.bin"},"ids":{}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{"assets/a.scene":"../secret.bin"},"ids":{}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{"assets/a.scene":"/etc/passwd"},"ids":{}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{"assets/a.scene":"sub\\abc.bin"},"ids":{}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{},"ids":{"../escape.scene":"ab12cd34ef"}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{},"ids":{"/abs.scene":"ab12cd34ef"}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{},"ids":{"assets\\a.scene":"ab12cd34ef"}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{},"ids":{},"chunks":{"assets/m.glb#c0":"../chunk.bin"}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{},"ids":{},"chunks":{"../m.glb#c0":"chunk.bin"}}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{},"ids":{},"game":"../evil.cs"}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{},"ids":{},"game":"/abs/Game.cs"}""")]
    [InlineData("""{"format":"icicle.assetManifest@1","assets":{},"ids":{},"game":"src\\Game.cs"}""")]
    public void AssetManifestParseRejectsUnsafePaths(string json)
    {
        Assert.Throws<FormatException>(() => AssetManifest.Parse(json));
    }
}
