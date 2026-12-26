using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Textures;

namespace Icicle.Render.Tests;

public sealed class AssetResidencyTests
{
    private static BakedTexture Wrap(int size)
    {
        var levels = new List<byte[]>();
        for (var s = size; s >= 1; s >>= 1) levels.Add(new byte[s * s * 4]);
        return new BakedTexture
        {
            ColorSpace = TextureColorSpace.Linear,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearRepeat,
            SourceSize = (size, size),
            Width = size,
            Height = size,
            Levels = levels,
        };
    }

    private static (uint Group, uint Layer) Slot(TextureTable table, uint handle) =>
        (table.Words[(int)handle * TextureTable.WordsPerEntry], table.Words[(int)handle * TextureTable.WordsPerEntry + 1]);

    [Theory]
    [InlineData("reloaded")]
    [InlineData("released")]
    public async Task ARenamedTextureLeavesItsOldKeyToTheTextureNowNamedThat(string ev)
    {
        var source = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["assets/a.tex"] = RenderAssets.Texture.Encode!(Wrap(4)) });
        var registry = App.Assemble(
        [
            new PluginDefinition("icicle.residency_test", register: [RenderAssets.Texture]),
            new PluginDefinition("test.residency", register: [source]),
        ]).Registry;
        using var assets = new AssetStore(registry);
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = new TexturePages(
            session,
            new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1),
            groups: [new TexturePageGroup(GpuTextureFormat.Rgba8Unorm, 4, 4, TextureUsage.Wrap), new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 16, 1, TextureUsage.Atlas)]);
        using var table = new TextureTable();
        using var residency = new AssetResidency(session, assets, pages, table);

        var renamed = assets.Create("icicle.texture:assets/a.tex", Wrap(4));
        assets.ApplyPending();
        residency.BeginFrame([new AssetResidencyEvent(renamed, "loaded")]);
        await AssetAuthoring.MoveAsync(assets, "assets/a.tex", "assets/b.tex");
        await assets.SettledAsync();
        var takesOldName = assets.Create("icicle.texture:assets/a.tex", Wrap(4));
        assets.ApplyPending();
        residency.BeginFrame([new AssetResidencyEvent(takesOldName, "loaded")]);
        var oldNameSlot = Slot(table, table.HandleOf("icicle.texture:assets/a.tex"));

        residency.BeginFrame([new AssetResidencyEvent(renamed, ev)]);

        Assert.Equal(oldNameSlot, Slot(table, table.HandleOf("icicle.texture:assets/a.tex")));
        if (ev == "reloaded") Assert.Equal(residency.TextureHandleOf(renamed), table.HandleOf("icicle.texture:assets/b.tex"));
    }
}
