using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Render.Tests;

public sealed class TexturePlacementTests
{
    // A 4x4 Texture is one page of plain texels: 144 by 144 of 4 bytes, and a quarter of them again.
    private const ulong PageBytes = 103_680;

    private static TexturePages SmallPages(GpuSession session) =>
        new(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1), atlas: new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 16));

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

    private static int Used(TexturePages pages) => pages.Stats().Single(static s => s.Key == "pages/rgba8unorm").Slots.Used;

    /// <summary>The group a handle names and what is behind it: the atlas layer, or the page that holds a small wrap Texture.</summary>
    internal static (uint Group, uint Place) Slot(TextureTable table, uint handle)
    {
        var entry = table.Words.Slice((int)handle * TextureTable.WordsPerEntry, TextureTable.WordsPerEntry);
        return (entry[0], entry[0] < 4u ? table.Words[(int)entry[1]] : entry[1]);
    }

    private static (uint Group, uint Place) At(TextureTableEntry entry) => ((uint)entry.Group, (uint)entry.Layer);

    [Fact]
    public void Replace_PointsTheKeyAtTheNewTextureBeforeFreeingTheOldOne()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        using var table = new TextureTable();
        var placement = new TexturePlacement(pages, table, "test:key");

        var first = placement.Replace(Wrap(4));
        Assert.Equal(new TexturePlacementResult(true), first);
        Assert.Equal(table.HandleOf("test:key"), placement.Handle);
        var firstSlot = Slot(table, placement.Handle);

        Assert.True(placement.Replace(Wrap(4)).Placed);
        Assert.Equal(1, Used(pages));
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
        Assert.Equal(1, Used(pages));
    }

    [Fact]
    public void Replace_ReturnsABudgetRefusalAndPlacesNothing()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        pages.Budget = 0;
        using var table = new TextureTable();
        var placement = new TexturePlacement(pages, table, "test:key");

        var refused = placement.Replace(Wrap(4));

        Assert.False(refused.Placed);
        Assert.Contains("Residency Budget", refused.Reason);
        Assert.Equal(0u, placement.Handle);
        Assert.Equal(0, Used(pages));
    }

    [Fact]
    public void Replace_UnderAOnePageBudget_FreesTheOldTextureToMakeRoomForTheNewOne()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        pages.Budget = PageBytes;
        using var table = new TextureTable(pages.White);
        var placement = new TexturePlacement(pages, table, "test:key");
        placement.Replace(Wrap(4));

        Assert.Equal(new TexturePlacementResult(true), placement.Replace(Wrap(4)));
        Assert.Equal(1, Used(pages));

        // Once the old Texture is gone there is nothing to roll back to: the key shows white and nothing is freed twice.
        var handle = placement.Handle;
        device.FailWriteTexture = true;
        Assert.Throws<InvalidOperationException>(() => placement.Replace(Wrap(4)));
        Assert.Equal(0u, placement.Handle);
        Assert.Equal(At(pages.White), Slot(table, handle));
        device.FailWriteTexture = false;
        placement.Release(TexturePlaceholder.White);
        Assert.Equal(0, Used(pages));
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
        Assert.Equal(0, Used(pages));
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
            Assert.Equal(1, Used(pages));
        }
    }

    [Fact]
    public void Release_WhenThePlaceholderCannotBeMade_ThrowsAndKeepsTheTexturePlaced()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = SmallPages(session);
        using var table = new TextureTable();
        var placement = new TexturePlacement(pages, table, "test:key");
        placement.Replace(Wrap(4));
        var handle = placement.Handle;
        var slot = Slot(table, handle);

        device.FailCreateTexture = true;
        Assert.Throws<InvalidOperationException>(() => placement.Release(TexturePlaceholder.White));

        Assert.Equal(handle, placement.Handle);
        Assert.Equal(slot, Slot(table, handle));
        Assert.Equal(1, Used(pages));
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
        var secondSlot = Slot(table, second.Handle);

        first.Release(TexturePlaceholder.White);
        var third = new TexturePlacement(pages, table, "test:third");
        third.Replace(Wrap(4));

        Assert.NotEqual(secondSlot, Slot(table, third.Handle));
        Assert.Equal(2, Used(pages));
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

        Assert.Equal(0, pages.Holes.Single().Y);
    }
}
