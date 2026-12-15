using System.Collections;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Sprites;
using Icicle.Render.Textures;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

public sealed class ExtractHotPathTests
{
    private sealed class ThrowingEmptyEntitySet : IReadOnlySet<Entity>
    {
        public int Count => 0;
        public bool Contains(Entity item) => throw new InvalidOperationException("Contains should not be called when empty.");
        public IEnumerator<Entity> GetEnumerator() => Enumerable.Empty<Entity>().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public bool IsProperSubsetOf(IEnumerable<Entity> other) => throw new NotSupportedException();
        public bool IsProperSupersetOf(IEnumerable<Entity> other) => throw new NotSupportedException();
        public bool IsSubsetOf(IEnumerable<Entity> other) => throw new NotSupportedException();
        public bool IsSupersetOf(IEnumerable<Entity> other) => throw new NotSupportedException();
        public bool Overlaps(IEnumerable<Entity> other) => throw new NotSupportedException();
        public bool SetEquals(IEnumerable<Entity> other) => throw new NotSupportedException();
    }

    private static void AssertMatchesNaive(SortedSprites sorted, Dictionary<int, (uint Hi, uint Lo, int Bucket)> model)
    {
        var expectedSlots = model
            .OrderBy(static kv => kv.Value.Hi)
            .ThenBy(static kv => kv.Value.Lo)
            .ThenBy(static kv => kv.Key)
            .Select(static kv => kv.Key)
            .ToArray();

        Assert.Equal(expectedSlots.Length, sorted.Slots.Count);
        var slotWords = sorted.SlotWords;
        Assert.Equal(expectedSlots.Length, slotWords.Length);
        for (var i = 0; i < expectedSlots.Length; i++)
        {
            Assert.Equal(expectedSlots[i], sorted.Slots[i]);
            Assert.Equal((uint)expectedSlots[i], slotWords[i]);
        }

        var expectedSegs = new List<SpriteSegment>();
        if (expectedSlots.Length > 0)
        {
            var first = 0;
            var bucket = model[expectedSlots[0]].Bucket;
            for (var i = 1; i <= expectedSlots.Length; i++)
            {
                if (i < expectedSlots.Length && model[expectedSlots[i]].Bucket == bucket) continue;
                expectedSegs.Add(new SpriteSegment(first, i - first, bucket));
                if (i < expectedSlots.Length)
                {
                    first = i;
                    bucket = model[expectedSlots[i]].Bucket;
                }
            }
        }
        Assert.Equal(expectedSegs, sorted.Segments);
    }

    [Fact]
    public void SortedSpritesMatchesNaiveAcrossRandomDuplicatesUpdatesRemovalsAndFullResort()
    {
        const int count = 10_000;
        var rng = new Random(1337);
        var sorted = new SortedSprites();
        var model = new Dictionary<int, (uint Hi, uint Lo, int Bucket)>(count);

        // Initial 10k population with common zeroed bytes (typical layer=0, groupOrder=0) and frequent duplicate keys.
        var dupKeys = new SortKeyValue[64];
        for (var i = 0; i < dupKeys.Length; i++)
            dupKeys[i] = SortKeyPacker.Pack(0, rng.Next(-4, 5), (float)(rng.NextDouble() * 100.0 - 50.0), 0);

        for (var slot = 0; slot < count; slot++)
        {
            var key = (slot & 3) == 0
                ? dupKeys[rng.Next(dupKeys.Length)]
                : SortKeyPacker.Pack(0, rng.Next(-100, 100), (float)(rng.NextDouble() * 2000.0 - 1000.0), 0);
            var bucket = rng.Next(0, 4);
            sorted.Set(slot, key, bucket);
            model[slot] = (key.Hi, key.Lo, bucket);
        }
        Assert.True(sorted.Update());
        AssertMatchesNaive(sorted, model);
        Assert.False(sorted.Update());

        // No-op rewrite with identical key & bucket must report no change.
        var sample = model[42];
        sorted.Set(42, new SortKeyValue(sample.Hi, sample.Lo), sample.Bucket);
        Assert.False(sorted.Update());

        // Small partial update (< 128 entries -> insertion sort + merge path).
        for (var i = 0; i < 40; i++)
        {
            var slot = rng.Next(count);
            var key = new SortKeyValue((uint)rng.Next(), (uint)rng.Next());
            var bucket = rng.Next(0, 5);
            sorted.Set(slot, key, bucket);
            model[slot] = (key.Hi, key.Lo, bucket);
        }
        Assert.True(sorted.Update());
        AssertMatchesNaive(sorted, model);

        // Large partial update with all 8 bytes varying (radix sort all passes) + simultaneous deletions.
        for (var i = 0; i < 1500; i++)
        {
            var slot = rng.Next(count);
            if ((i & 3) == 0)
            {
                sorted.Delete(slot);
                model.Remove(slot);
            }
            else
            {
                var hi = ((uint)rng.Next(0, 65536) << 16) | (uint)rng.Next(0, 65536);
                var lo = ((uint)rng.Next(0, 65536) << 16) | (uint)rng.Next(0, 65536);
                var bucket = rng.Next(0, 4);
                sorted.Set(slot, new SortKeyValue(hi, lo), bucket);
                model[slot] = (hi, lo, bucket);
            }
        }
        Assert.True(sorted.Update());
        AssertMatchesNaive(sorted, model);

        // Delete-only update (movedCount == 0).
        var toDelete = model.Keys.Take(250).ToArray();
        foreach (var s in toDelete)
        {
            sorted.Delete(s);
            model.Remove(s);
        }
        Assert.True(sorted.Update());
        AssertMatchesNaive(sorted, model);

        // Full resort (_kept.Count == 0): overwrite all remaining slots with all-identical keys (tie-break strictly by slot).
        var shared = new SortKeyValue(0x1234_5678u, 0x9ABC_DEF0u);
        foreach (var s in model.Keys.ToArray())
        {
            var bucket = s & 1;
            sorted.Set(s, shared, bucket);
            model[s] = (shared.Hi, shared.Lo, bucket);
        }
        Assert.True(sorted.Update());
        AssertMatchesNaive(sorted, model);

        // Delete everything and re-populate one slot.
        foreach (var s in model.Keys.ToArray())
        {
            sorted.Delete(s);
            model.Remove(s);
        }
        Assert.True(sorted.Update());
        AssertMatchesNaive(sorted, model);

        sorted.Set(7, new SortKeyValue(1u, 2u), 3);
        model[7] = (1u, 2u, 3);
        Assert.True(sorted.Update());
        AssertMatchesNaive(sorted, model);
    }

    [Fact]
    public void VisibilityDrawnSkipsContainsWhenHiddenSetIsEmptyAndRespectsOnlyFlag()
    {
        var empty = new ThrowingEmptyEntitySet();
        var e = Entity.FromParts(1, 0);
        var hideNone = new RenderHiddenState(empty, Only: false, Version: 1);
        var isolateNone = new RenderHiddenState(empty, Only: true, Version: 2);

        Assert.True(VisibilityComponents.Drawn("visible", hideNone, e));
        Assert.True(VisibilityComponents.Drawn(0u, hideNone, e));
        Assert.False(VisibilityComponents.Drawn("visible", isolateNone, e));
        Assert.False(VisibilityComponents.Drawn(0u, isolateNone, e));
        Assert.False(VisibilityComponents.Drawn("hidden", hideNone, e));
        Assert.False(VisibilityComponents.Drawn(1u, hideNone, e));

        var other = Entity.FromParts(2, 0);
        var nonEmpty = new HashSet<Entity> { e };
        var hideE = new RenderHiddenState(nonEmpty, Only: false, Version: 3);
        var isolateE = new RenderHiddenState(nonEmpty, Only: true, Version: 4);

        Assert.False(VisibilityComponents.Drawn("visible", hideE, e));
        Assert.True(VisibilityComponents.Drawn("visible", hideE, other));
        Assert.True(VisibilityComponents.Drawn(0u, isolateE, e));
        Assert.False(VisibilityComponents.Drawn(0u, isolateE, other));
    }

    private static float[] Translate(float x, float y, float z) =>
        [1f, 0f, 0f, x, 0f, 1f, 0f, y, 0f, 0f, 1f, z];

    private static InstanceRecord MakeInstance(float[] world, uint material = 0u) => new()
    {
        World = world,
        Bounds = [0f, 0f, 0f, 1f],
        FirstCluster = 0u,
        ClusterCount = 1u,
        Material = material,
    };

    [Fact]
    public void InstancePoolAdvancePrevWorldsAndDenseLookupHandleAllSlotTransitions()
    {
        using var pool = new InstancePool();

        // Dense edge cases: Entity(0), generation collision at same index, temp bit 63, overflow index.
        var eZero = 0UL;
        var eZeroGen1 = 1UL << 32;
        var eTemp = Entity.Temporary(0u).Raw;
        var eOverflow = 2_200_000UL;

        var s0 = pool.Allocate(eZero, 1);
        var s1 = pool.Allocate(eZeroGen1, 1);
        var s2 = pool.Allocate(eTemp, 1);
        var s3 = pool.Allocate(eOverflow, 2);

        Assert.Equal(4, pool.Entities);
        Assert.Equal(new InstanceSlots(s0, 1), pool.SlotsOf(eZero));
        Assert.Equal(new InstanceSlots(s1, 1), pool.SlotsOf(eZeroGen1));
        Assert.Equal(new InstanceSlots(s2, 1), pool.SlotsOf(eTemp));
        Assert.Equal(new InstanceSlots(s3, 2), pool.SlotsOf(eOverflow));
        Assert.Null(pool.SlotsOf(2UL << 32));

        // Fresh slot gets initial world mirrored into prevWorlds.
        var w1 = Translate(1f, 2f, 3f);
        pool.Write(s0, MakeInstance(w1));
        Assert.Equal(w1, pool.PrevWorlds.Slice(s0 * 12, 12).ToArray());

        // Second write while still fresh updates prevWorlds immediately.
        var w1b = Translate(4f, 5f, 6f);
        pool.WriteWorld(s0, 1, w1b);
        Assert.Equal(w1b, pool.PrevWorlds.Slice(s0 * 12, 12).ToArray());

        // Frame 1 advance: clears fresh, latches drawnWorlds = w1b, keeps prevWorlds = w1b.
        pool.AdvancePrevWorlds();
        Assert.Equal(w1b, pool.PrevWorlds.Slice(s0 * 12, 12).ToArray());

        // Stationary frame: prevWorlds stays w1b.
        pool.AdvancePrevWorlds();
        Assert.Equal(w1b, pool.PrevWorlds.Slice(s0 * 12, 12).ToArray());

        // Moved slot: prevWorlds stays w1b during the write frame, then lags by 1 advance.
        var w2 = Translate(10f, 0f, 0f);
        pool.WriteWorld(s0, 1, w2);
        Assert.Equal(w1b, pool.PrevWorlds.Slice(s0 * 12, 12).ToArray());
        pool.AdvancePrevWorlds();
        Assert.Equal(w1b, pool.PrevWorlds.Slice(s0 * 12, 12).ToArray());
        pool.AdvancePrevWorlds();
        Assert.Equal(w2, pool.PrevWorlds.Slice(s0 * 12, 12).ToArray());

        // Freed + reallocated + written in the SAME frame must NOT be overwritten by previous owner's drawnWorlds.
        pool.WriteWorld(s0, 1, Translate(20f, 0f, 0f));
        pool.AdvancePrevWorlds(); // drawnWorlds[s0] = 20, _drawnSlots has s0
        pool.Free(eZero);
        Assert.Equal(3, pool.Entities);
        Assert.Null(pool.SlotsOf(eZero));
        Assert.Equal(new float[12], pool.PrevWorlds.Slice(s0 * 12, 12).ToArray());

        var eReuse = Entity.FromParts(0, 2).Raw;
        var sReuse = pool.Allocate(eReuse, 1);
        Assert.Equal(s0, sReuse);
        var wNew = Translate(99f, 1f, 2f);
        pool.Write(sReuse, MakeInstance(wNew));
        pool.AdvancePrevWorlds();
        Assert.Equal(wNew, pool.PrevWorlds.Slice(sReuse * 12, 12).ToArray());

        // Written + freed + reallocated WITHOUT write before AdvancePrevWorlds must keep slot fresh for next frame's write.
        pool.WriteWorld(sReuse, 1, Translate(50f, 0f, 0f));
        pool.Free(eReuse);
        var eReuse2 = Entity.FromParts(0, 3).Raw;
        var sReuse2 = pool.Allocate(eReuse2, 1);
        Assert.Equal(s0, sReuse2);
        pool.AdvancePrevWorlds();
        var wDelayed = Translate(77f, 8f, 9f);
        pool.Write(sReuse2, MakeInstance(wDelayed));
        Assert.Equal(wDelayed, pool.PrevWorlds.Slice(sReuse2 * 12, 12).ToArray());

        // Free remaining slots and confirm no stale entries resurrect on AdvancePrevWorlds.
        pool.Free(eReuse2);
        pool.Free(eZeroGen1);
        pool.Free(eTemp);
        pool.Free(eOverflow);
        Assert.Equal(0, pool.Entities);
        pool.AdvancePrevWorlds();
        Assert.Equal(new float[12], pool.PrevWorlds.Slice(s0 * 12, 12).ToArray());
    }

    [Fact]
    public async Task SpritePoolDenseLookupAndExtractOneEntryCachesSkipRedundantLookups()
    {
        using var direct = new SpritePool();
        var e0 = Entity.FromParts(0, 0);
        var e0Gen1 = Entity.FromParts(0, 1);
        var eTemp = Entity.Temporary(0u);
        var eHigh = Entity.FromParts(2_200_000u, 0);

        var d0 = direct.Allocate(e0);
        var d1 = direct.Allocate(e0Gen1);
        var d2 = direct.Allocate(eTemp);
        var d3 = direct.Allocate(eHigh);
        Assert.Equal(d0, direct.SlotOf(e0));
        Assert.Equal(d1, direct.SlotOf(e0Gen1));
        Assert.Equal(d2, direct.SlotOf(eTemp));
        Assert.Equal(d3, direct.SlotOf(eHigh));
        Assert.Null(direct.SlotOf(Entity.FromParts(0, 2)));
        direct.Free(e0);
        Assert.Null(direct.SlotOf(e0));
        Assert.Equal(d1, direct.SlotOf(e0Gen1));

        var app = App.Create(new AppOptions(Plugins: [SpritePlugin.Plugin]));
        await app.StartAsync();
        try
        {
            var pool = app.World.GetObjectResource<SpritePool>(SpritePool.Resource)!;
            var texCalls = 0;
            var matCalls = 0;
            var bucketCalls = 0;
            var sizeCalls = 0;
            pool.TextureHandle = t => { texCalls++; return t + 100u; };
            pool.MaterialSlot = m => { matCalls++; return m + 10u; };
            pool.DrawBucket = m => { bucketCalls++; return (int)(m % 3u); };
            pool.TextureSize = _ => { sizeCalls++; return (2f, 4f); };

            var spawned = new List<Entity>(16);
            for (var i = 0; i < 16; i++)
            {
                var e = app.World.Spawn();
                app.World.Insert(e, CoreComponents.Transform.Init(("translation", new[] { (float)i, 0f, 0f })));
                app.World.Insert(e, SpriteComponents.Sprite.Init(("texture", 7u), ("material", 2u), ("flags", 5u)));
                spawned.Add(e);
            }

            app.Step(1.0 / 60.0);

            Assert.Equal(1, texCalls);
            Assert.Equal(1, matCalls);
            Assert.Equal(1, bucketCalls);
            Assert.Equal(1, sizeCalls);
            Assert.Equal(16, pool.Sorted.Slots.Count);

            var slot = pool.SlotOf(spawned[3])!.Value;
            var rec = pool.Records.Slice(slot * SpritePool.RecordWords, SpritePool.RecordWords);
            var recF = MemoryMarshal.Cast<uint, float>(rec);
            Assert.Equal(3f, recF[3]);
            Assert.Equal(1f, recF[SpritePool.WordColor]);
            Assert.Equal(1f, recF[SpritePool.WordRect + 2]);
            Assert.Equal(2f, recF[SpritePool.WordSize]);
            Assert.Equal(4f, recF[SpritePool.WordSize + 1]);
            Assert.Equal(0.5f, recF[SpritePool.WordAnchor]);
            Assert.Equal(107u, rec[SpritePool.WordTexture]);
            Assert.Equal(12u, rec[SpritePool.WordMaterial]);
            Assert.Equal(5u, rec[SpritePool.WordFlags]);
            Assert.Equal(0u, rec[27]);

            app.World.Despawn(spawned[0]);
            app.Step(1.0 / 60.0);
            Assert.Null(pool.SlotOf(spawned[0]));
            Assert.Equal(15, pool.Sorted.Slots.Count);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private sealed class ParallelCpuHost : IHost
    {
        public string Name => "test-parallel-cpu";
        public bool SharedMemory => true;
        public bool Threads => true;
        public bool CanBlock => true;
        public int CoreBudget => 4;
    }

    [Fact]
    public async Task SpriteKeysSystemRunsInParallelAndMatchesSingleThreadDeterministically()
    {
        var layers = new SortingLayer[]
        {
            new("ground", [0f, 0f, 1f]),
            new("topdown", [0f, -1f, 0f]),
            new("iso", [0.5f, -0.8660254f, 0.25f]),
        };

        await using var singleApp = App.Create(new AppOptions(
            Plugins: [SpritePlugin.Plugin],
            Host: new ParallelCpuHost(),
            ExecutorMode: ExecutorMode.Single));
        await using var parallelApp = App.Create(new AppOptions(
            Plugins: [SpritePlugin.Plugin],
            Host: new ParallelCpuHost(),
            ExecutorMode: ExecutorMode.Parallel,
            Workers: 4));

        var postUpdate = parallelApp.GetScheduleReport().Schedules.Single(static s => s.Id == CoreSchedules.PostUpdate);
        var keysSys = postUpdate.Systems.Single(static s => s.Id == SpritePlugin.KeysSystem.Id);
        Assert.False(keysSys.Exclusive);
        Assert.False(keysSys.Pinned);
        Assert.Equal("sprites", keysSys.Parallel);
        Assert.Equal(32, keysSys.SlicePartitions);

        await singleApp.StartAsync();
        await parallelApp.StartAsync();

        singleApp.World.InsertObjectResource<IReadOnlyList<SortingLayer>>(SpriteComponents.SortingLayers, layers);
        parallelApp.World.InsertObjectResource<IReadOnlyList<SortingLayer>>(SpriteComponents.SortingLayers, layers);

        const int count = 8192;
        var rng = new Random(2026);
        var singleEntities = new Entity[count];
        var parallelEntities = new Entity[count];

        for (var i = 0; i < count; i++)
        {
            var layer = (uint)(i % 4);
            var order = (i % 17) - 8;
            var x = (i & 31) == 0 ? -0f : (float)(rng.NextDouble() * 400.0 - 200.0);
            var y = (i & 63) == 1 ? float.NaN : (float)(rng.NextDouble() * 400.0 - 200.0);
            var z = (i & 15) == 0 ? 0f : (float)(rng.NextDouble() * 50.0 - 25.0);
            float[] translation = [x, y, z];

            singleEntities[i] = singleApp.World.Spawn(
                CoreComponents.Transform.Init(("translation", translation)),
                SpriteComponents.Sorting.Init(("layer", layer), ("order", order)),
                SpriteComponents.Sprite.Init(("texture", 1u)));
            parallelEntities[i] = parallelApp.World.Spawn(
                CoreComponents.Transform.Init(("translation", translation)),
                SpriteComponents.Sorting.Init(("layer", layer), ("order", order)),
                SpriteComponents.Sprite.Init(("texture", 1u)));
        }

        singleApp.Step(1.0 / 60.0);
        parallelApp.Step(1.0 / 60.0);

        AssertSortKeysEqual(singleApp.World, singleEntities, parallelApp.World, parallelEntities);

        for (var i = 0; i < count; i += 2)
        {
            float[] moved = [(float)(rng.NextDouble() * 200.0 - 100.0), (float)(rng.NextDouble() * 200.0 - 100.0), (float)(i % 13)];
            singleApp.World.Insert(singleEntities[i], CoreComponents.Transform.Init(("translation", moved)));
            parallelApp.World.Insert(parallelEntities[i], CoreComponents.Transform.Init(("translation", moved)));
        }

        singleApp.Step(1.0 / 60.0);
        parallelApp.Step(1.0 / 60.0);

        AssertSortKeysEqual(singleApp.World, singleEntities, parallelApp.World, parallelEntities);
    }

    private static void AssertSortKeysEqual(World a, Entity[] aEnts, World b, Entity[] bEnts)
    {
        for (var i = 0; i < aEnts.Length; i++)
        {
            var ka = a.Get(aEnts[i], SpriteComponents.SortKey)!;
            var kb = b.Get(bEnts[i], SpriteComponents.SortKey)!;
            Assert.Equal((uint)ka["hi"]!, (uint)kb["hi"]!);
            Assert.Equal((uint)ka["lo"]!, (uint)kb["lo"]!);
        }
    }

    [Fact]
    public async Task SpriteExtractParallelMatchesSerialBitForBitAndDeduplicatesDelegateLookups()
    {
        const int initialCount = 8192;
        await using var app = App.Create(new AppOptions(
            Plugins: [SpritePlugin.Plugin],
            Host: new ParallelCpuHost(),
            ExecutorMode: ExecutorMode.Parallel,
            Workers: 4));
        await app.StartAsync();

        app.World.InsertObjectResource<IReadOnlyList<SortingLayer>>(
            SpriteComponents.SortingLayers,
            [
                new SortingLayer("bg", [0f, 0f, 1f]),
                new SortingLayer("world", [0f, -1f, 0f]),
                new SortingLayer("fg", [0.25f, 0.75f, 0.5f]),
            ]);

        var pool = app.World.GetObjectResource<SpritePool>(SpritePool.Resource)!;

        // Non-atomic counters + plain Dictionary mutations verify thread-safety and per-extract deduplication.
        var texCalls = 0;
        var imgCalls = 0;
        var matCalls = 0;
        var bucketCalls = 0;
        var sizeCalls = 0;
        var texMap = new Dictionary<uint, uint>();
        var imgMap = new Dictionary<uint, uint>();
        var matMap = new Dictionary<uint, uint>();
        var bucketMap = new Dictionary<uint, int>();
        var sizeMap = new Dictionary<uint, (float, float)>();

        pool.TextureHandle = t => { texCalls++; var v = t + 100u; texMap[t] = v; return v; };
        pool.ImageHandle = img => { imgCalls++; var v = img + 500u; imgMap[img] = v; return v; };
        pool.MaterialSlot = m => { matCalls++; var v = m + 10u; matMap[m] = v; return v; };
        pool.DrawBucket = m => { bucketCalls++; var v = (int)(m % 3u); bucketMap[m] = v; return v; };
        pool.TextureSize = t => { sizeCalls++; var v = (t * 2f + 4f, t * 3f + 8f); sizeMap[t] = v; return v; };

        using var refPool = new SpritePool
        {
            TextureHandle = static t => t + 100u,
            ImageHandle = static img => img + 500u,
            MaterialSlot = static m => m + 10u,
            DrawBucket = static m => (int)(m % 3u),
            TextureSize = static t => (t * 2f + 4f, t * 3f + 8f),
        };

        var rng = new Random(4096);
        var entities = new List<Entity>(initialCount + 256);
        var added = new List<Entity>(initialCount);

        for (var i = 0; i < initialCount; i++)
        {
            var isHidden = (i % 7) == 0;
            var isImage = (i % 5) == 0;
            var tex = (uint)(1 + (i & 1)); // alternating 1u, 2u
            var img = (uint)(10 + (i & 1)); // alternating 10u, 11u
            var mat = (uint)(2 + (i & 1)); // alternating 2u, 3u
            var useDefaultSize = (i % 3) != 0;
            var layer = (uint)(i % 3);
            // Frequent duplicate sort keys (same layer, order, translation).
            var order = (i & 15) == 0 ? 0 : (i % 9) - 4;
            float[] translation = (i & 15) == 0
                ? [1f, 2f, 3f]
                : [(float)(rng.NextDouble() * 100.0 - 50.0), (float)(rng.NextDouble() * 100.0 - 50.0), (float)(i % 11)];

            var e = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", translation)),
                SpriteComponents.Sorting.Init(("layer", layer), ("order", order)),
                SpriteComponents.Sprite.Init(
                    ("source", isImage ? "image" : "texture"),
                    ("texture", tex),
                    ("image", img),
                    ("rect", new[] { 0f, 0f, (i & 1) == 0 ? 1f : 0.5f, 1f }),
                    ("color", new[] { 1f, (i % 4) * 0.25f, 0.5f, 1f }),
                    ("size", useDefaultSize ? new[] { 0f, 0f } : new[] { 16f + (i % 8), 24f }),
                    ("anchor", new[] { 0.5f, (i & 1) == 0 ? 0.5f : 0f }),
                    ("flags", (uint)(i & 7)),
                    ("material", mat)));
            if (isHidden)
                app.World.Insert(e, VisibilityComponents.Visibility.Init(("mode", "hidden")));
            entities.Add(e);
            added.Add(e);
        }

        // Frame 1: initial spawn with mixed visible/hidden, alternating tex/img/mat, shared & unique keys.
        app.Step(1.0 / 60.0);
        SyncReferenceSpritePool(app.World, refPool, added, []);
        AssertSpritePoolsBitIdentical(refPool, pool, entities);
        if (Environment.ProcessorCount > 1)
        {
            Assert.Equal(2, texCalls);
            Assert.Equal(2, imgCalls);
            Assert.Equal(2, matCalls);
            Assert.Equal(2, bucketCalls);
            Assert.Equal(2, sizeCalls);
        }

        // Frame 2: steady-state update (0 visibility flips -> 100% parallel write path).
        texCalls = imgCalls = matCalls = bucketCalls = sizeCalls = 0;
        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            app.World.Insert(e, CoreComponents.Transform.Init(
                ("translation", new[] { (float)(i % 97), (float)(rng.NextDouble() * 50.0 - 25.0), (float)(i % 5) })));
        }
        app.Step(1.0 / 60.0);
        SyncReferenceSpritePool(app.World, refPool, [], []);
        AssertSpritePoolsBitIdentical(refPool, pool, entities);
        if (Environment.ProcessorCount > 1)
        {
            Assert.Equal(2, texCalls);
            Assert.Equal(2, imgCalls);
            Assert.Equal(2, matCalls);
            Assert.Equal(2, bucketCalls);
            Assert.Equal(2, sizeCalls);
        }

        // Frame 3: interleaved hide + show + despawn + spawn (exercises deterministic free-list replay).
        texCalls = imgCalls = matCalls = bucketCalls = sizeCalls = 0;
        var removed = new List<Entity>();
        var newlyAdded = new List<Entity>();
        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            if (i % 19 == 0)
            {
                app.World.Despawn(e);
                removed.Add(e);
            }
            else if (i % 7 == 0)
            {
                // Previously hidden -> becomes visible.
                app.World.Insert(e, VisibilityComponents.Visibility.Init(("mode", "inherited")));
            }
            else if (i % 11 == 0)
            {
                // Previously visible -> becomes hidden.
                app.World.Insert(e, VisibilityComponents.Visibility.Init(("mode", "hidden")));
            }
        }
        for (var i = 0; i < 64; i++)
        {
            var e = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { (float)i, -3f, 2f })),
                SpriteComponents.Sorting.Init(("layer", 1u), ("order", i % 5)),
                SpriteComponents.Sprite.Init(("texture", 1u), ("material", 2u)));
            entities.Add(e);
            newlyAdded.Add(e);
        }
        app.Step(1.0 / 60.0);
        SyncReferenceSpritePool(app.World, refPool, newlyAdded, removed);
        AssertSpritePoolsBitIdentical(refPool, pool, entities);
        if (Environment.ProcessorCount > 1)
        {
            Assert.Equal(2, texCalls);
            Assert.Equal(2, imgCalls);
            Assert.Equal(2, matCalls);
            Assert.Equal(2, bucketCalls);
            Assert.Equal(2, sizeCalls);
        }

        // Frame 4: post-transition steady-state verification.
        texCalls = imgCalls = matCalls = bucketCalls = sizeCalls = 0;
        for (var i = 0; i < entities.Count; i += 3)
        {
            if (app.World.Alive(entities[i]))
                app.World.Insert(entities[i], CoreComponents.Transform.Init(("translation", new[] { (float)(i % 41), 1f, 0f })));
        }
        app.Step(1.0 / 60.0);
        SyncReferenceSpritePool(app.World, refPool, [], []);
        AssertSpritePoolsBitIdentical(refPool, pool, entities);
    }

    private static void SyncReferenceSpritePool(World world, SpritePool refPool, IReadOnlyList<Entity> added, IReadOnlyList<Entity> removed)
    {
        var hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        var alive = world.Query(new QuerySpec([QueryTerm.Read(SpriteComponents.Sprite)]));
        for (var i = 0; i < added.Count; i++)
        {
            if (alive.Has(added[i]))
                refPool.Allocate(added[i]);
        }
        for (var i = 0; i < removed.Count; i++)
        {
            if (!alive.Has(removed[i]))
                refPool.Free(removed[i]);
        }

        var query = world.Query(new QuerySpec(
        [
            QueryTerm.Read(SpriteComponents.Sprite),
            QueryTerm.Read(CoreComponents.GlobalTransform),
            QueryTerm.Read(SpriteComponents.SortKey),
            QueryTerm.Read(VisibilityComponents.InheritedVisibility),
        ]));
        var sortKeyHiOff = SpriteComponents.SortKey.Schema.GetField("hi").WordOffset;
        var sortKeyLoOff = SpriteComponents.SortKey.Schema.GetField("lo").WordOffset;
        var gMatOff = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;
        var visOff = VisibilityComponents.InheritedVisibility.Schema.GetField("state").WordOffset;

        query.ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(SpriteComponents.Sprite, out var spCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol) ||
                !chunk.TryGetColumn(SpriteComponents.SortKey, out var kCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var vCol))
            {
                return;
            }
            var ents = chunk.Entities;
            var gf = gCol.Floats;
            var ku = kCol.Words;
            var vu = vCol.Words;
            var gStride = gCol.StrideWords;
            var kStride = kCol.StrideWords;
            var vStride = vCol.StrideWords;

            for (var r = from; r < to; r++)
            {
                var e = ents[r];
                if (!VisibilityComponents.Drawn(vu[r * vStride + visOff], hidden, e))
                {
                    refPool.Free(e);
                    continue;
                }
                var sp = spCol.Get<SpriteRow>(r);
                var data = new SpriteData
                {
                    Source = sp.Source == 1u ? "image" : "texture",
                    Texture = sp.Texture,
                    Image = sp.Image,
                    Rect = [sp.Rect.X, sp.Rect.Y, sp.Rect.Z, sp.Rect.W],
                    Color = [sp.Color.X, sp.Color.Y, sp.Color.Z, sp.Color.W],
                    Size = [sp.Size.X, sp.Size.Y],
                    Anchor = [sp.Anchor.X, sp.Anchor.Y],
                    Flags = sp.Flags,
                    Material = sp.Material,
                };
                var kBase = r * kStride;
                var key = new SortKeyValue(ku[kBase + sortKeyHiOff], ku[kBase + sortKeyLoOff]);
                refPool.Write(e, data, gf.Slice(r * gStride + gMatOff, 12), key);
            }
        });
        refPool.Sort();
    }

    private static void AssertSpritePoolsBitIdentical(SpritePool expected, SpritePool actual, IReadOnlyList<Entity> entities)
    {
        Assert.Equal(expected.SlotCount, actual.SlotCount);
        for (var i = 0; i < entities.Count; i++)
            Assert.Equal(expected.SlotOf(entities[i]), actual.SlotOf(entities[i]));
        Assert.True(expected.Records.SequenceEqual(actual.Records), "SpritePool record words differ from serial reference.");
        Assert.Equal(expected.Sorted.Slots, actual.Sorted.Slots);
        Assert.Equal(expected.Sorted.Segments, actual.Sorted.Segments);

        var expectedDirty = new List<(int First, int End)>();
        foreach (var run in expected.Dirty.DrainRuns(expected.SlotCount)) expectedDirty.Add(run);
        var actualDirty = new List<(int First, int End)>();
        foreach (var run in actual.Dirty.DrainRuns(actual.SlotCount)) actualDirty.Add(run);
        Assert.Equal(expectedDirty, actualDirty);
    }

    [Fact]
    public void SortedSpritesParallelRadixSortMatchesSerialAndNaiveAcrossMultiByteDuplicatesAndDeletes()
    {
        Assert.Equal(16, SortedSprites.KeySlotByteSize);

        const int count = 16_384;
        var rng = new Random(9001);
        var parallel = new SortedSprites();
        var serial = new SortedSprites();
        var model = new Dictionary<int, (uint Hi, uint Lo, int Bucket)>(count);

        void SetBoth(int slot, SortKeyValue key, int bucket)
        {
            parallel.Set(slot, key, bucket);
            serial.Set(slot, key, bucket);
            model[slot] = (key.Hi, key.Lo, bucket);
        }

        void DeleteBoth(int slot)
        {
            parallel.Delete(slot);
            serial.Delete(slot);
            model.Remove(slot);
        }

        void UpdateAndVerify()
        {
            var pChanged = parallel.Update();
            var sChanged = serial.Update(allowParallel: false);
            Assert.Equal(sChanged, pChanged);
            Assert.Equal(serial.Slots, parallel.Slots);
            Assert.Equal(serial.Segments, parallel.Segments);
            AssertMatchesNaive(parallel, model);
        }

        // Phase 1: Full initial populate (16,384 sparse slots) with all 8 bytes varying, heavy duplicates, and 7 buckets.
        var dupKeys = new SortKeyValue[32];
        for (var i = 0; i < dupKeys.Length; i++)
            dupKeys[i] = new SortKeyValue(
                ((uint)rng.Next(0, 65536) << 16) | (uint)rng.Next(0, 65536),
                ((uint)rng.Next(0, 65536) << 16) | (uint)rng.Next(0, 65536));

        for (var i = 0; i < count; i++)
        {
            var slot = i * 3 + (i & 1); // sparse across bitset words
            var key = (i & 3) == 0
                ? dupKeys[rng.Next(dupKeys.Length)]
                : new SortKeyValue(
                    ((uint)rng.Next(0, 65536) << 16) | (uint)rng.Next(0, 65536),
                    ((uint)rng.Next(0, 65536) << 16) | (uint)rng.Next(0, 65536));
            SetBoth(slot, key, rng.Next(0, 7));
        }
        UpdateAndVerify();
        Assert.False(parallel.Update());
        Assert.False(serial.Update(allowParallel: false));

        // Phase 2: Large partial update (>= 6,000 moved) + simultaneous deletions (~2,000 deleted) -> exercises _hasDeletes parallel scan + incremental merge.
        var allSlots = model.Keys.ToArray();
        for (var i = 0; i < 8_000; i++)
        {
            var slot = allSlots[(i * 7 + 3) % allSlots.Length];
            if ((i & 3) == 0)
            {
                DeleteBoth(slot);
            }
            else
            {
                var key = (i & 1) == 0
                    ? dupKeys[i % dupKeys.Length]
                    : new SortKeyValue(
                        ((uint)rng.Next(0, 65536) << 16) | (uint)rng.Next(0, 65536),
                        ((uint)rng.Next(0, 65536) << 16) | (uint)rng.Next(0, 65536));
                SetBoth(slot, key, rng.Next(0, 5));
            }
        }
        UpdateAndVerify();

        // Phase 3: Single-byte varying keys (tests byte-skipping optimization in parallel radix sort) + bucket-only flips.
        var remaining = model.Keys.ToArray();
        for (var i = 0; i < remaining.Length; i++)
        {
            var s = remaining[i];
            var key = new SortKeyValue(0x0042_0000u, (uint)((i * 37) & 0xFF) << 8);
            SetBoth(s, key, i % 4);
        }
        UpdateAndVerify();

        // Bucket-only update on 6,000 slots with identical keys.
        for (var i = 0; i < Math.Min(6_000, remaining.Length); i++)
        {
            var s = remaining[i];
            var cur = model[s];
            SetBoth(s, new SortKeyValue(cur.Hi, cur.Lo), (cur.Bucket + 1) % 4);
        }
        UpdateAndVerify();

        // Phase 4: All-identical keys (diff == 0UL early exit after parallel bitset scan -> strict ascending slot order).
        var shared = new SortKeyValue(0xDEAD_BEEFu, 0xCAFE_BABEu);
        foreach (var s in remaining)
            SetBoth(s, shared, s % 3);
        UpdateAndVerify();

        // Phase 5: Re-insert deleted slots + delete a few others in same batch -> tests deleted-then-reinserted slot in parallel scan.
        for (var i = 0; i < 5_000; i++)
        {
            var slot = i * 3 + (i & 1);
            if ((i & 7) == 0)
            {
                DeleteBoth(slot);
            }
            else
            {
                DeleteBoth(slot);
                SetBoth(slot, SortKeyPacker.Pack(i & 3, (i % 100) - 50, (float)(i * 0.125)), i % 6);
            }
        }
        UpdateAndVerify();
    }
}

[Collection("RenderLlvmpipeGpu")]
public sealed class ExtractHotPathGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-extract-hotpath";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
        public Func<string, RgbaImage, Task> WriteImageAsync => (_, _) => Task.CompletedTask;
    }

    private static async Task<JsonNode?> CallRpcAsync(App app, string methodId, JsonObject? parameters = null)
    {
        var entry = app.Registry.GetEntry(InspectionMethodDefinition.Kind, methodId)
            ?? throw new InvalidOperationException($"RPC method \"{methodId}\" is not registered.");
        return await entry.Value.InvokeAsync(parameters ?? new JsonObject(), new InspectionContext(app, new InspectionConnection()));
    }

    private static BakedTexture SolidTexture(byte r, byte g, byte b)
    {
        var bytes = new byte[4 * 4 * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = r;
            bytes[i + 1] = g;
            bytes[i + 2] = b;
            bytes[i + 3] = 255;
        }
        return new BakedTexture
        {
            ColorSpace = TextureColorSpace.Srgb,
            Usage = TextureUsage.Atlas,
            Sampler = SamplerKind.LinearClamp,
            SourceSize = (4, 4),
            Width = 4,
            Height = 4,
            Levels = [bytes],
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedTextureKeepsItsHandleOnMagentaEvenAfterLayerReuse(bool reload)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        var residency = app.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)!;
        var renderer = app.World.GetObjectResource<Renderer>(Renderer.Resource)!;
        renderer.Pages.Budgets = new Dictionary<string, ulong> { ["wrap/rgba8unorm-srgb/512"] = 0 };
        var table = renderer.Textures;
        uint[] Slot(uint h) => table.Words.Slice((int)h * TextureTable.WordsPerEntry, TextureTable.WordsPerEntry).ToArray();
        static BakedTexture Wrap(int size) => SolidTexture(0, 0, 0) with
        {
            Usage = TextureUsage.Wrap, Width = size, Height = size, SourceSize = (size, size),
            Levels = [new byte[size * size * 4]],
        };

        const string reference = "icicle.texture:test/a.tex";
        var handle = app.Assets.Create(reference, Wrap(reload ? 256 : 512));
        app.Step(1.0 / 60.0);
        var texture = residency.TextureHandleOf(handle);
        if (reload)
        {
            var original = Slot(texture);
            app.Assets.Replace(reference, Wrap(512));
            var other = app.Assets.Create("icicle.texture:test/b.tex", Wrap(256));
            app.Step(1.0 / 60.0);
            Assert.Equal(original, Slot(residency.TextureHandleOf(other)));
        }
        Assert.Equal("refused", residency.Report().Assets.Single(a => a.Asset == reference).Placement);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo(handle)!.State);
        Assert.Equal(texture, residency.TextureHandleOf(handle));
        table.Place("expected", renderer.Pages.Magenta);
        Assert.Equal(Slot(table.HandleOf("expected")), Slot(texture));
    }

    [Fact]
    public async Task TextureOverItsSizeTierBudgetIsDowngradedOneTierAndReportsBothSizes()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        var residency = app.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)!;
        var renderer = app.World.GetObjectResource<Renderer>(Renderer.Resource)!;
        renderer.Pages.Budgets = new Dictionary<string, ulong> { ["wrap/rgba8unorm-srgb/512"] = 0 };
        int Used256() => renderer.Pages.Stats().Single(s => s.Key == "wrap/rgba8unorm-srgb/256").Layers.Used;

        const string reference = "icicle.texture:test/big.tex";
        app.Assets.Create(reference, SolidTexture(0, 0, 0) with
        {
            Usage = TextureUsage.Wrap, Width = 512, Height = 512, SourceSize = (512, 512),
            Levels = [new byte[512 * 512 * 4], new byte[256 * 256 * 4]],
        });
        app.Step(1.0 / 60.0);

        var record = residency.Report().Assets.Single(a => a.Asset == reference);
        Assert.Equal("downgraded", record.Placement);
        Assert.Equal(512, record.FromSize);
        Assert.Equal(256, record.ToSize);
        Assert.Contains("Residency Budget", record.Reason);
        Assert.Equal(1, Used256());
    }

    [Fact]
    public async Task AssetResidencyTextureHandleOfCachesZeroAllocAndInvalidatesOnReleaseAndReplace()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: host));
        await app.StartAsync();
        try
        {
            var residency = app.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)!;
            var renderer = app.World.GetObjectResource<Renderer>(Renderer.Resource)!;

            Assert.Equal(0u, residency.TextureHandleOf(0u));
            Assert.Equal(0u, residency.TextureHandleOf(999_999u));

            var handle = app.Assets.Create("icicle.texture:hotpath/a.tex", SolidTexture(255, 0, 0));
            app.Step(1.0 / 60.0);

            var expected = renderer.Textures.HandleOf("icicle.texture:hotpath/a.tex");
            Assert.NotEqual(0u, expected);
            Assert.Equal(expected, residency.TextureHandleOf(handle));

            // Warm call already cached; 10k steady-state lookups must allocate 0 bytes.
            uint acc = 0u;
            var allocated = Allocations.Measure(() =>
            {
                acc = 0u;
                for (var i = 0; i < 10_000; i++)
                    acc ^= residency.TextureHandleOf(handle);
            });
            Assert.Equal(0u, acc);
            Assert.Equal(0L, allocated);

            // Release invalidates cache and remaps table slot to white fallback without throwing.
            Assert.True(app.Assets.Release("icicle.texture:hotpath/a.tex"));
            app.Step(1.0 / 60.0);
            var afterRelease = residency.TextureHandleOf(handle);
            Assert.Equal(expected, afterRelease);

            // Replace re-populates cache cleanly and stays zero-alloc.
            var replaced = app.Assets.Replace("icicle.texture:hotpath/a.tex", SolidTexture(0, 255, 0));
            app.Step(1.0 / 60.0);
            Assert.Equal(expected, residency.TextureHandleOf(replaced));

            Assert.Equal(0L, Allocations.Measure(() =>
            {
                for (var i = 0; i < 10_000; i++)
                    acc ^= residency.TextureHandleOf(replaced);
            }));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task LightmapPluginEarlyExitsWithoutBakeAndClearsWhenDisabledOrCleared()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var meshH = app.Assets.Create("icicle.mesh:lmhp", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var matH = app.Assets.Create("icicle.material:lmhpmat", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)));

            var floor = app.World.Spawn();
            app.World.Insert(floor, CoreComponents.Transform.Init(("translation", new[] { 0f, -0.5f, 0f }), ("scale", new[] { 4f, 0.2f, 4f })));
            app.World.Insert(floor, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));
            app.World.Insert(floor, LightmapPlugin.LightmapStatic.Init());

            var dynamicBox = app.World.Spawn();
            app.World.Insert(dynamicBox, CoreComponents.Transform.Init(("translation", new[] { 0.5f, 0.25f, 0f })));
            app.World.Insert(dynamicBox, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));

            app.Step(1.0 / 60.0);

            var target = app.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!;
            var instances = target.Instances;
            var floorSlots = instances.SlotsOf(floor.Raw)!.Value;
            var dynSlots = instances.SlotsOf(dynamicBox.Raw)!.Value;
            var floorAt = floorSlots.First * InstancePool.RecordWords;
            var dynAt = dynSlots.First * InstancePool.RecordWords;

            Assert.Equal(0u, instances.Words[floorAt + 26]);
            Assert.Equal(0u, instances.Words[floorAt + 27]);

            // When no lightmap is baked and pool has never been populated by LightmapPlugin, ExtractSystem exits early.
            instances.WriteLightmap(floorSlots.First, floorSlots.Count, 42u, 99u, 1f, 2f, 3f, 4f);
            app.Step(1.0 / 60.0);
            Assert.Equal(42u, instances.Words[floorAt + 26]);
            instances.WriteLightmap(floorSlots.First, floorSlots.Count, 0u, 0u, 0f, 0f, 0f, 0f);

            // Bake lightmap + probes and verify static + dynamic instances are populated.
            await CallRpcAsync(app, "lightmap.bake", new JsonObject
            {
                ["atlasSize"] = 64,
                ["samples"] = 4,
                ["bounces"] = 1,
                ["texelsPerUnit"] = 2,
                ["probeSpacing"] = 2,
                ["bakeDirect"] = true,
            });
            app.Step(1.0 / 60.0);
            Assert.NotEqual(0u, instances.Words[floorAt + 26]);
            Assert.NotEqual(0u, instances.Words[floorAt + 27]);
            Assert.NotEqual(0u, instances.Words[dynAt + 27]);

            // Disabling LightmapGI triggers one zeroing pass across all instances.
            app.World.InsertResource(LightmapPlugin.LightmapGI, ("enabled", 0u));
            app.Step(1.0 / 60.0);
            Assert.Equal(0u, instances.Words[floorAt + 26]);
            Assert.Equal(0u, instances.Words[floorAt + 27]);
            Assert.Equal(0u, instances.Words[dynAt + 27]);

            // Switching to hybrid re-populates with hybrid flag bit (2u) set.
            app.World.InsertResource(LightmapPlugin.LightmapGI, ("enabled", 1u), ("mode", "hybrid"));
            app.Step(1.0 / 60.0);
            Assert.NotEqual(0u, instances.Words[floorAt + 26]);
            Assert.NotEqual(0u, instances.Words[floorAt + 27] & 2u);

            // Switching to realtime clears cleanly.
            app.World.InsertResource(LightmapPlugin.LightmapGI, ("enabled", 1u), ("mode", "realtime"));
            app.Step(1.0 / 60.0);
            Assert.Equal(0u, instances.Words[floorAt + 26]);
            Assert.Equal(0u, instances.Words[floorAt + 27]);
            Assert.Equal(0u, instances.Words[dynAt + 27]);

            // Re-enable baked then clear via RPC -> clears cleanly.
            app.World.InsertResource(LightmapPlugin.LightmapGI, ("enabled", 1u), ("mode", "baked"));
            app.Step(1.0 / 60.0);
            Assert.NotEqual(0u, instances.Words[floorAt + 26]);

            await CallRpcAsync(app, "lightmap.clear");
            app.Step(1.0 / 60.0);
            Assert.Equal(0u, instances.Words[floorAt + 26]);
            Assert.Equal(0u, instances.Words[floorAt + 27]);
            Assert.Equal(0u, instances.Words[dynAt + 27]);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
