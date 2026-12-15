using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Render.Tests;

public sealed class TexturePlacementTests
{
    private static readonly TexturePageGroup Wrap4 = new(GpuTextureFormat.Rgba8Unorm, 4, 1, TextureUsage.Wrap);
    private static readonly TexturePageGroup Wrap2 = new(GpuTextureFormat.Rgba8Unorm, 2, 1, TextureUsage.Wrap);
    private static readonly TexturePageGroup Atlas = new(GpuTextureFormat.Rgba8UnormSrgb, 16, 1, TextureUsage.Atlas);

    private static TexturePages SmallPages(GpuSession session, params TexturePageGroup[] groups) =>
        new(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1, groups: groups.Length > 0 ? groups : [Wrap4, Wrap2, Atlas]);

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

    private static BakedTexture Sprite(int width, int height) => new()
    {
        ColorSpace = TextureColorSpace.Srgb,
        Usage = TextureUsage.Atlas,
        Sampler = SamplerKind.NearestClamp,
        SourceSize = (width, height),
        Width = width,
        Height = height,
        Levels = [new byte[width * height * 4]],
    };

    private static int Used(TexturePages pages, TexturePageGroup group) =>
        pages.Stats().Single(s => s.Key == group.Key).Layers.Used;

    private static (uint Group, uint Layer) Slot(TextureTable table, uint handle) =>
        (table.Words[(int)handle * TextureTable.WordsPerEntry], table.Words[(int)handle * TextureTable.WordsPerEntry + 1]);

    private static (uint Group, uint Layer) At(TextureTableEntry entry) => ((uint)entry.Group, (uint)entry.Layer);

    [Fact]
    public void Replace_PointsTheKeyAtTheNewTextureBeforeFreeingTheOldOne()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        using var table = new TextureTable();
        var placement = new TexturePlacement(pages, table, "test:key");

        var first = placement.Replace(Wrap(4));
        Assert.Equal(new TexturePlacementResult(true, 4, null), first);
        Assert.Equal(table.HandleOf("test:key"), placement.Handle);
        var firstSlot = Slot(table, placement.Handle);

        Assert.True(placement.Replace(Wrap(4)).Placed);
        Assert.Equal(1, Used(pages, Wrap4));
        Assert.Equal(table.HandleOf("test:key"), placement.Handle);
        Assert.NotEqual(firstSlot, Slot(table, placement.Handle));
    }

    [Fact]
    public void Replace_KeepsTheOldTexturePlacedWhenTheUploadThrows()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        using var table = new TextureTable();
        var placement = new TexturePlacement(pages, table, "test:key");
        placement.Replace(Wrap(4));
        var handle = placement.Handle;
        var slot = Slot(table, handle);

        device.FailWriteTexture = true;
        Assert.Throws<InvalidOperationException>(() => placement.Replace(Wrap(4)));

        Assert.Equal(handle, placement.Handle);
        Assert.Equal(slot, Slot(table, handle));
        Assert.Equal(1, Used(pages, Wrap4));
    }

    [Fact]
    public void Replace_ReturnsABudgetRefusalAndPlacesNothing()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        pages.Budgets = new Dictionary<string, ulong>(StringComparer.Ordinal) { [Wrap4.Key] = 0 };
        using var table = new TextureTable();
        var placement = new TexturePlacement(pages, table, "test:key");

        var refused = placement.Replace(Wrap(4));

        Assert.False(refused.Placed);
        Assert.Contains("Residency Budget", refused.Reason);
        Assert.Equal(0u, placement.Handle);
        Assert.Equal(0, Used(pages, Wrap4));
    }

    [Fact]
    public void Replace_UnderAOneLayerBudget_FreesTheOldTextureToMakeRoomForTheNewOne()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        pages.Budgets = new Dictionary<string, ulong>(StringComparer.Ordinal) { [Wrap4.Key] = Wrap4.LayerBytes() };
        using var table = new TextureTable(pages.White);
        var placement = new TexturePlacement(pages, table, "test:key");
        placement.Replace(Wrap(4));

        Assert.Equal(new TexturePlacementResult(true, 4, null), placement.Replace(Wrap(4)));
        Assert.Equal(1, Used(pages, Wrap4));
        Assert.Equal(1, pages.Stats().Single(s => s.Key == Wrap4.Key).Layers.Capacity);

        // Once the old Texture is gone there is nothing to roll back to: the key shows white and nothing is freed twice.
        var handle = placement.Handle;
        device.FailWriteTexture = true;
        Assert.Throws<InvalidOperationException>(() => placement.Replace(Wrap(4)));
        Assert.Equal(0u, placement.Handle);
        Assert.Equal(At(pages.White), Slot(table, handle));
        device.FailWriteTexture = false;
        placement.Release(TexturePlaceholder.White);
        Assert.Equal(0, Used(pages, Wrap4));
    }

    [Fact]
    public void Replace_WithDowngrade_DropsTopMipsUntilASmallerSizeTierHasRoom()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        pages.Budgets = new Dictionary<string, ulong>(StringComparer.Ordinal) { [Wrap4.Key] = 0 };
        using var table = new TextureTable();
        var placement = new TexturePlacement(pages, table, "test:key");

        Assert.False(placement.Replace(Wrap(4)).Placed);
        var downgraded = placement.Replace(Wrap(4), downgrade: true);

        Assert.True(downgraded.Placed);
        Assert.Equal(2, downgraded.Width);
        Assert.Contains($"{Wrap4.Key} needs", downgraded.Reason);
        Assert.Equal(1, Used(pages, Wrap2));
        Assert.Equal(0, Used(pages, Wrap4));

        // Past the smallest Size Tier the refusal names the last tier tried.
        pages.Budgets = new Dictionary<string, ulong>(StringComparer.Ordinal) { [Wrap4.Key] = 0, [Wrap2.Key] = 0 };
        var other = new TexturePlacement(pages, table, "test:other");
        var refused = other.Replace(Wrap(4), downgrade: true);
        Assert.False(refused.Placed);
        Assert.StartsWith("No Texture Page Group holds", refused.Reason);
    }

    [Fact]
    public void Release_FreesTheTextureOnceAndPointsTheKeyAtTheRequestedPlaceholder()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        using var table = new TextureTable();
        var placement = new TexturePlacement(pages, table, "test:key");
        placement.Replace(Wrap(4));
        var handle = placement.Handle;

        placement.Release(TexturePlaceholder.White);
        placement.Release(TexturePlaceholder.White);

        Assert.Equal(0u, placement.Handle);
        Assert.Equal(0, Used(pages, Wrap4));
        Assert.Equal(At(pages.White), Slot(table, handle));
        placement.Release(TexturePlaceholder.Magenta);
        Assert.Equal(At(pages.Magenta), Slot(table, handle));

        // A key that never held a Texture still gets the placeholder.
        var never = new TexturePlacement(pages, table, "test:never");
        never.Release(TexturePlaceholder.Magenta);
        Assert.Equal(At(pages.Magenta), Slot(table, table.HandleOf("test:never")));
    }

    [Fact]
    public void Release_AfterThePagesOrTheirDeviceAreGone_ChangesNothing()
    {
        // Pages disposed: nothing is freed and no placeholder is created.
        {
            using var device = new FaultingGpuDevice();
            using var session = GpuSession.CreateBorrowed(device);
            var pages = SmallPages(session);
            using var table = new TextureTable();
            var placement = new TexturePlacement(pages, table, "test:key");
            placement.Replace(Wrap(4));
            var handle = placement.Handle;
            var slot = Slot(table, handle);

            pages.Dispose();
            device.FailCreateTexture = true;
            device.FailWriteTexture = true;
            placement.Release(TexturePlaceholder.Magenta);

            Assert.Equal(0u, placement.Handle);
            Assert.Equal(slot, Slot(table, handle));
        }

        // Device lost: the same.
        {
            using var device = new FaultingGpuDevice();
            using var session = GpuSession.CreateBorrowed(device);
            using var pages = SmallPages(session);
            using var table = new TextureTable();
            var placement = new TexturePlacement(pages, table, "test:key");
            placement.Replace(Wrap(4));
            var handle = placement.Handle;
            var slot = Slot(table, handle);

            device.TriggerLost();
            device.FailCreateTexture = true;
            device.FailWriteTexture = true;
            placement.Release(TexturePlaceholder.Magenta);

            Assert.Equal(0u, placement.Handle);
            Assert.Equal(slot, Slot(table, handle));
            Assert.Equal(1, Used(pages, Wrap4));
        }
    }

    [Fact]
    public void Release_ToWhiteWithoutAnSrgbAtlasGroup_ThrowsAndKeepsTheTexturePlaced()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session, Wrap4);
        using var table = new TextureTable();
        var placement = new TexturePlacement(pages, table, "test:key");
        placement.Replace(Wrap(4));
        var handle = placement.Handle;
        var slot = Slot(table, handle);

        Assert.Throws<ArgumentOutOfRangeException>(() => placement.Release(TexturePlaceholder.White));

        Assert.Equal(handle, placement.Handle);
        Assert.Equal(slot, Slot(table, handle));
        Assert.Equal(1, Used(pages, Wrap4));
    }

    [Fact]
    public void Release_FreesTheTextureThisPlacementPlacedEvenWhenAnotherHasTakenItsKey()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        using var table = new TextureTable();
        var first = new TexturePlacement(pages, table, "test:key");
        var second = new TexturePlacement(pages, table, "test:key");
        first.Replace(Wrap(4));
        second.Replace(Wrap(4));
        var secondLayer = Slot(table, second.Handle).Layer;

        first.Release(TexturePlaceholder.White);
        var third = new TexturePlacement(pages, table, "test:third");
        third.Replace(Wrap(4));

        Assert.NotEqual(secondLayer, Slot(table, third.Handle).Layer);
        Assert.Equal(2, Used(pages, Wrap4));
    }

    [Fact]
    public void Moved_KeepsAnAtlasEntryFreeableAfterARepackMovedIt()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        using var table = new TextureTable(pages.White);
        var first = new TexturePlacement(pages, table, "test:first");
        var second = new TexturePlacement(pages, table, "test:second");
        pages.OnRepack = moves =>
        {
            table.Move(moves);
            second.Moved(moves);
        };
        first.Replace(Sprite(12, 4));
        second.Replace(Sprite(12, 4));
        first.Release(TexturePlaceholder.White);

        // No shelf fits a 12x8 sprite, so the atlas is repacked first: the second sprite moves up to the top row.
        new TexturePlacement(pages, table, "test:third").Replace(Sprite(12, 8));
        second.Release(TexturePlaceholder.White);

        Assert.Equal(0, pages.Holes(2).Single().Y);
    }
}
