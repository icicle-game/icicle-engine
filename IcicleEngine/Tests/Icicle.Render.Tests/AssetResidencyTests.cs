using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Materials;
using Icicle.Render.Textures;

namespace Icicle.Render.Tests;

public sealed class AssetResidencyTests
{
    private sealed class Stage : IDisposable
    {
        private readonly FaultingGpuDevice _device = new();
        private readonly GpuSession _session;
        private readonly TexturePages _pages;

        public Stage()
        {
            Assets = new AssetStore(App.Assemble(
            [
                new PluginDefinition("icicle.residency_test", register: [RenderAssets.Texture, RenderAssets.Material]),
                new PluginDefinition("test.residency", register: [new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["assets/a.tex"] = RenderAssets.Texture.Encode!(Wrap(1024)) })]),
            ]).Registry);
            _session = GpuSession.CreateBorrowed(_device);
            _pages = new TexturePages(
                _session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1), atlas: new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 16));
            Residency = new AssetResidency(_session, Assets, _pages, Table);
        }

        public AssetStore Assets { get; }
        public TextureTable Table { get; } = new();
        public AssetResidency Residency { get; }

        public uint Load(string reference, object data)
        {
            var handle = Assets.Create(reference, data);
            Assets.ApplyPending();
            Residency.BeginFrame([new AssetResidencyEvent(handle, "loaded")]);
            return handle;
        }

        public void Change(uint handle, object data)
        {
            Assets.Replace(Assets.GetInfo(handle)!.Ref, data);
            Assets.ApplyPending();
            Residency.BeginFrame([new AssetResidencyEvent(handle, "reloaded")]);
        }

        public PagedTexture PagesOf(string reference)
        {
            _ = Table.Words;
            return Table.PageTables.Single(placed => placed.First == (int)Table.Words[8 * (int)Table.HandleOf(reference) + 1]).Texture;
        }

        public void Dispose()
        {
            Residency.Dispose();
            Table.Dispose();
            _pages.Dispose();
            _session.Dispose();
            Assets.Dispose();
            _device.Dispose();
        }
    }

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

    [Fact]
    public async Task ATextureThatIsRenamedKeepsThoseWhoSampleItByHandle()
    {
        using var stage = new Stage();
        var handle = stage.Load("icicle.texture:assets/a.tex", Wrap(1024));
        Assert.Equal(stage.Table.HandleOf("icicle.texture:assets/a.tex"), stage.Residency.TextureHandleOf(handle));

        await AssetAuthoring.MoveAsync(stage.Assets, "assets/a.tex", "assets/b.tex");
        await stage.Assets.SettledAsync();
        stage.Residency.BeginFrame([new AssetResidencyEvent(handle, "reloaded")]);

        Assert.Equal(stage.Table.HandleOf("icicle.texture:assets/b.tex"), stage.Residency.TextureHandleOf(handle));
        Assert.True(stage.PagesOf("icicle.texture:assets/b.tex").KeptWhole);
    }

    [Fact]
    public void ATextureIsKeptWholeWhileViewsDoNotSeeAllThatSamplesIt()
    {
        using var stage = new Stage();
        stage.Load("icicle.texture:assets/a.tex", Wrap(1024));
        MaterialData Material(AlphaMode mode) => MaterialData.Create(
            BuiltInShadingModels.Unlit,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorTexture"] = "icicle.texture:assets/a.tex" },
            new RenderState { AlphaMode = mode });
        var pages = stage.PagesOf("icicle.texture:assets/a.tex");
        var first = stage.Load("icicle.material:first", Material(AlphaMode.Mask));
        var second = stage.Load("icicle.material:second", Material(AlphaMode.Opaque));
        Assert.True(pages.KeptWhole);

        stage.Change(first, Material(AlphaMode.Opaque));
        Assert.False(pages.KeptWhole);

        // A Sprite or a Decal has it.
        stage.Residency.KeepTexturesOf(second);
        Assert.True(pages.KeptWhole);
        stage.Residency.BeginFrame([new AssetResidencyEvent(second, "released")]);
        Assert.False(pages.KeptWhole);
    }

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
            new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1),
            atlas: new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 16));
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
        var oldNameSlot = TexturePlacementTests.Slot(table, table.HandleOf("icicle.texture:assets/a.tex"));

        residency.BeginFrame([new AssetResidencyEvent(renamed, ev)]);

        Assert.Equal(oldNameSlot, TexturePlacementTests.Slot(table, table.HandleOf("icicle.texture:assets/a.tex")));
        if (ev == "reloaded") Assert.Equal(residency.TextureHandleOf(renamed), table.HandleOf("icicle.texture:assets/b.tex"));
    }
}
