using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Textures;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

public sealed class TextureStreamerTests
{
    private const ulong PageBytes = 5 * PagedTexture.SlotSize * PagedTexture.SlotSize;

    /// <summary>Texture Pages in plain texels with a place for the chunks of the Textures in them.</summary>
    private sealed class Stage : IDisposable
    {
        private readonly IGpu _gpu;
        private readonly GpuSession _native;
        private readonly ConcurrentDictionary<string, byte[]> _chunks = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TextureTableEntry> _entries = new(StringComparer.Ordinal);

        private Stage(IGpu gpu, GpuSession native)
        {
            (_gpu, _native) = (gpu, native);
            Session = GpuSession.CreateBorrowed(new CompressedTextureTests.StrippedFeaturesDevice(native.Device, new HashSet<string>()));
            Pages = new TexturePages(Session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1));
            Table = new TextureTable(Pages.White);
        }

        public static async Task<Stage> CreateAsync()
        {
            var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
            return new Stage(gpu, await GpuSession.CreateAsync(gpu));
        }

        public GpuSession Session { get; }
        public TexturePages Pages { get; }
        public TextureTable Table { get; }
        public List<string> Read { get; } = [];
        public string? Broken { get; set; }

        public BakedTexture Add(string key, int size, int seed = 1)
        {
            var texture = TexturePagesGpuTests.Noise(size, size, SamplerKind.LinearRepeat, seed);
            var entry = _entries[key] = Pages.AddStreamed(TextureTile.Split(texture, key, (id, bytes) => _chunks[id] = bytes), async id =>
            {
                lock (Read) Read.Add(id);
                await Task.Yield();
                return id == Broken ? throw new IOException("the disk is broken.") : _chunks[id];
            });
            Table.Place(key, entry);
            return texture;
        }

        public void Remove(string key) => Pages.Remove(_entries[key]);

        public PagedTexture this[string key] => _entries[key].Pages!;

        /// <summary>How many pages of each level of a Texture are there, the finest first.</summary>
        public string Held(string key)
        {
            var pages = this[key];
            return string.Join(' ', Enumerable.Range(0, pages.PagedLevels).Select(level =>
                pages.Pages().Count(page => page.Level == level && pages.Holds(page))));
        }

        /// <summary>One frame of a View that samples these pages.</summary>
        public void Draw(string view, params (string Key, TexturePage Page)[] sampled) => Draw([view], sampled);

        public void Draw(string[] views, params (string Key, TexturePage Page)[] sampled)
        {
            Pages.Streamer.Tick();
            Table.Upload(Session);
            foreach (var view in views) Note(view, sampled);
            Pages.Streamer.OnSubmitted();
        }

        private void Note(string view, (string Key, TexturePage Page)[] sampled)
        {
            if (Pages.Streamer.FeedbackOf(view, Table) is not { } buffer) return;
            var bits = new uint[buffer.Size / 4];
            foreach (var (key, page) in sampled)
            {
                var word = Table.PageTables.Single(placed => placed.Texture == this[key]).First + this[key].IndexOf(page);
                bits[word >> 5] |= 1u << (word & 31);
            }
            Session.Device.Queue.WriteBuffer(buffer, 0, MemoryMarshal.AsBytes(bits.AsSpan()));
        }

        public async Task SettleAsync(string view, params (string Key, TexturePage Page)[] sampled)
        {
            do Draw(view, sampled);
            while (await Pages.Streamer.SettleAsync(static step => step()));
        }

        public void Dispose()
        {
            Table.Dispose();
            Pages.Dispose();
            Session.Dispose();
            _native.Dispose();
            (_gpu as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task ATextureThatFitsIsLoadedWholeWithTheCoarseLevelsFirst()
    {
        using var stage = await Stage.CreateAsync();
        var texture = stage.Add("a", 1024);

        // Without reading anything it has the levels that came with it.
        Assert.Equal("0 0 4 1", stage.Held("a"));
        Assert.Empty(stage.Read);
        await TexturePagesGpuTests.AssertShowsAsync(stage.Session, stage.Pages, stage.Table, "a", texture, 2.5f);

        Assert.True(await stage.Pages.Streamer.SettleAsync(static step => step()));

        Assert.Equal("64 16 4 1", stage.Held("a"));
        Assert.Equal(["a/1-0-0.bin", "a/0-0-0.bin", "a/0-1-0.bin", "a/0-0-1.bin", "a/0-1-1.bin"], stage.Read);
        Assert.False(stage.Pages.Streamer.Asks);
        Assert.Null(stage.Pages.Streamer.FeedbackOf("view", stage.Table));
        foreach (var lod in (float[])[0f, 0.5f, 1f, 2f, 3.5f]) await TexturePagesGpuTests.AssertShowsAsync(stage.Session, stage.Pages, stage.Table, "a", texture, lod);
        Assert.False(await stage.Pages.Streamer.SettleAsync(static step => step()));
    }

    [Fact]
    public async Task WhatDoesNotFitIsLoadedWhereViewsSampleIt()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 40 * PageBytes;
        stage.Add("a", 1024);
        stage.Add("b", 1024, seed: 2);

        await stage.SettleAsync("view", ("a", new TexturePage(0, 5, 2)), ("a", new TexturePage(0, 6, 2)), ("b", new TexturePage(2, 1, 0)));

        // The pages themselves, and for each the ones it lies in; what came with the Textures may stay as there is room.
        Assert.True(stage.Pages.Streamer.Asks);
        Assert.Equal("2 2 4 1", stage.Held("a"));
        Assert.Equal("0 0 4 1", stage.Held("b"));
        Assert.True(stage["a"].Holds(new TexturePage(0, 5, 2)));
        Assert.True(stage["a"].Holds(new TexturePage(1, 3, 1)));
        Assert.Equal(["a/1-0-0.bin", "a/0-1-0.bin"], stage.Read);
    }

    [Fact]
    public async Task WhereNotEvenThatFitsTheFinestLevelsAreGivenUpFirst()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 30 * PageBytes;
        stage.Add("a", 1024);
        stage.Add("b", 1024, seed: 2);
        (string, TexturePage)[] everything =
        [
            .. from key in (string[])["a", "b"] from y in Enumerable.Range(0, 8) from x in Enumerable.Range(0, 8) select (key, new TexturePage(0, x, y)),
        ];

        await stage.SettleAsync("view", everything);

        // Two tails and all pages of both but those of the two finest levels are 12; 18 of the 32 of the next level fit.
        Assert.Equal("0 16 4 1", stage.Held("a"));
        Assert.Equal("0 2 4 1", stage.Held("b"));
        Assert.Equal(30, stage.Pages.Stats().Single(static s => s.Key == "pages/rgba8unorm").Slots.Used);
    }

    [Fact]
    public async Task PagesNoViewSamplesAnyMoreGiveWayLongestAgoFirst()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 16 * PageBytes;
        stage.Add("a", 1024);
        var tiles = Enumerable.Range(0, 5).Select(static i => ("a", new TexturePage(0, i, 0))).ToArray();

        foreach (var tile in tiles) await stage.SettleAsync("view", tile);
        Assert.Equal("5 3 4 1", stage.Held("a"));

        await stage.SettleAsync("view", [.. from y in (int[])[4, 5] from x in (int[])[0, 1] select ("a", new TexturePage(0, x, y))]);

        // Of the 5 pages to come, one of them in level 1, 2 find room; the 256 texel level has one that was never sampled.
        Assert.Equal("7 4 3 1", stage.Held("a"));
        Assert.False(stage["a"].Holds(new TexturePage(2, 1, 1)));
        Assert.Equal([false, false, true, true, true], tiles.Select(tile => stage["a"].Holds(tile.Item2)));
    }

    [Fact]
    public async Task EveryViewCountsUntilItIsNotDrawnForAWhile()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 9 * PageBytes;
        stage.Add("a", 1024);
        var (left, right) = (("a", new TexturePage(0, 0, 0)), ("a", new TexturePage(0, 7, 7)));
        await stage.SettleAsync("one", left);
        await stage.SettleAsync("two", right);
        Assert.Equal((1, 1), (stage["a"].SlotOf(left.Item2) >= 0 ? 1 : 0, stage["a"].SlotOf(right.Item2) >= 0 ? 1 : 0));

        for (var i = 0; i < 310; i++) await stage.SettleAsync("two", right);
        await stage.SettleAsync("two", right, ("a", new TexturePage(0, 7, 6)), ("a", new TexturePage(0, 6, 7)));

        Assert.False(stage["a"].Holds(left.Item2));
        Assert.True(stage["a"].Holds(right.Item2));
    }

    [Fact]
    public async Task AViewThatSamplesTheSameAsksForNoFurtherFrames()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 40 * PageBytes;
        stage.Add("a", 1024);
        var asked = 0;
        stage.Pages.Streamer.OnWorkReady = () => Interlocked.Increment(ref asked);

        await stage.SettleAsync("view", ("a", new TexturePage(0, 5, 2)));
        Assert.NotEqual(0, asked);

        asked = 0;
        stage.Draw("view", ("a", new TexturePage(0, 5, 2)));
        await stage.Pages.Streamer.SettleAsync(static step => step());
        Assert.Equal(0, asked);

        // Drawn again while the first is still read back, it is not noted, so another frame has to be.
        stage.Draw("view", ("a", new TexturePage(0, 5, 2)));
        stage.Draw("view", ("a", new TexturePage(0, 1, 1)));
        await stage.Pages.Streamer.SettleAsync(static step => step());
        Assert.InRange(asked, 1, 2);
    }

    [Fact]
    public async Task ViewsNoteWhatTheySampleInTheSameFrames()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 40 * PageBytes;
        stage.Add("a", 1024);
        var page = ("a", new TexturePage(0, 5, 2));
        await stage.SettleAsync("left", page);
        await stage.SettleAsync("right", page);

        // Else the frame that the end of one reading asks for would find the other one not at its end, over and over.
        stage.Draw("left", page);
        Assert.Null(stage.Pages.Streamer.FeedbackOf("right", stage.Table));
        await stage.Pages.Streamer.SettleAsync(static step => step());
        var asked = 0;
        stage.Pages.Streamer.OnWorkReady = () => Interlocked.Increment(ref asked);
        stage.Draw(["left", "right"], page);
        Assert.False(await stage.Pages.Streamer.SettleAsync(static step => step()));
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task ACaptureDoesNotWaitForTheNextFrameOfAnotherView()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 40 * PageBytes;
        stage.Add("a", 1024);
        var page = ("a", new TexturePage(0, 5, 2));
        await stage.SettleAsync("window", page);
        await stage.SettleAsync("capture", page);
        stage.Draw("capture", page);
        stage.Draw("window", page);
        // The window was drawn while the capture's pages were read back.
        Assert.True(await stage.Pages.Streamer.SettleAsync(static step => step()));

        stage.Draw("capture", page);

        Assert.False(await stage.Pages.Streamer.SettleAsync(static step => step(), stage.Pages.Streamer.Frame));
    }

    [Fact]
    public async Task TheRoomOfATextureThatIsNotStreamedGoesToOnesThatAre()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 90 * PageBytes;
        var whole = stage.Pages.Add(TexturePagesGpuTests.Noise(1024, 256, SamplerKind.LinearRepeat, seed: 2));
        stage.Add("a", 1024);
        await stage.Pages.Streamer.SettleAsync(static step => step());
        Assert.NotEqual("64 16 4 1", stage.Held("a"));

        stage.Pages.Remove(whole);
        await stage.Pages.Streamer.SettleAsync(static step => step());

        Assert.Equal("64 16 4 1", stage.Held("a"));
    }

    [Fact]
    public async Task ATileThatCannotBeReadIsReportedInTheNextFrame()
    {
        using var stage = await Stage.CreateAsync();
        stage.Broken = "a/1-0-0.bin";
        stage.Add("a", 2048);
        await stage.Pages.Streamer.SettleAsync(static step => step());

        var log = new AdvancedRenderUnitTests.ListLogger();
        stage.Pages.Streamer.Tick(log);
        stage.Pages.Streamer.Tick(log);

        Assert.Contains("the disk is broken", Assert.Single(log.Entries).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATileThatCannotBeReadLeavesTheCoarserLevelInItsPlace()
    {
        using var stage = await Stage.CreateAsync();
        stage.Broken = "a/1-0-0.bin";
        stage.Add("a", 2048);

        await stage.Pages.Streamer.SettleAsync(static step => step());

        // Level 1 has four tiles, of which one is broken, and level 0 has sixteen, of which four lie in that one.
        Assert.Equal("192 48 16 4 1", stage.Held("a"));
        Assert.Equal(1, stage.Pages.Streamer.Stats().FailedTiles);
        Assert.Equal((192 + 48 + 16 + 4 + 1 + 1, 256 + 64 + 16 + 4 + 1 + 1), TextureStreamer.PagesOf(stage["a"]));
        Assert.Single(stage.Read, "a/1-0-0.bin");
    }

    [Fact]
    public async Task ATextureCanGoWhileItsTilesAreRead()
    {
        using var stage = await Stage.CreateAsync();
        stage.Add("a", 1024);
        stage.Pages.Streamer.Tick();
        stage.Remove("a");
        var b = stage.Add("b", 512, seed: 2);

        await stage.Pages.Streamer.SettleAsync(static step => step());

        Assert.Equal("16 4 1", stage.Held("b"));
        Assert.Equal(22, stage.Pages.Stats().Single(static s => s.Key == "pages/rgba8unorm").Slots.Used);
        await TexturePagesGpuTests.AssertShowsAsync(stage.Session, stage.Pages, stage.Table, "b", b, 0f);
    }

    [Fact]
    public async Task ATextureThatHasToStayWholeTakesTheRoomOfOnesThatCanGiveItUp()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 90 * PageBytes;
        stage.Add("a", 1024);
        await stage.Pages.Streamer.SettleAsync(static step => step());
        Assert.Equal("64 16 4 1", stage.Held("a"));

        var whole = TexturePagesGpuTests.Noise(1024, 256, SamplerKind.LinearRepeat, seed: 2);
        stage.Table.Place("whole", stage.Pages.Add(whole));

        Assert.True(stage["a"].Pages().Count(stage["a"].Holds) <= 66);
        await TexturePagesGpuTests.AssertShowsAsync(stage.Session, stage.Pages, stage.Table, "whole", whole, 0f);
        Assert.Contains("budget", Assert.Throws<ArgumentOutOfRangeException>(() => stage.Pages.Add(TexturePagesGpuTests.Noise(1024, 1024, SamplerKind.LinearRepeat))).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ATextureKeptWholeIsLoadedWithoutAnyViewSamplingIt()
    {
        using var stage = await Stage.CreateAsync();
        stage.Pages.Budget = 30 * PageBytes;
        stage.Add("a", 1024);
        stage.Add("b", 512, seed: 2);
        stage.Pages.Streamer.KeepWhole(stage["b"], true);

        await stage.SettleAsync("view", ("a", new TexturePage(2, 0, 0)));
        Assert.Equal("16 4 1", stage.Held("b"));

        // From then on it gives way as others do.
        stage.Pages.Streamer.KeepWhole(stage["b"], false);
        await stage.SettleAsync("view", [.. stage["a"].Pages().Where(static page => page.Level == 0).Take(20).Select(static page => ("a", page))]);
        Assert.NotEqual("16 4 1", stage.Held("b"));
    }
}
