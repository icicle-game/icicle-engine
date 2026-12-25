using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Icicle.Core.Tests;

public sealed class CoreHotPathTests
{
    private static IRegistry BuildRegistry(params IRegistrable[] items)
    {
        var plugin = new PluginDefinition("test.hotpath", register: items);
        return App.Assemble([plugin]).Registry;
    }

    [Fact]
    public void WorldLeafAndSubtreeDespawnAreZeroAllocAndReentrantSafe()
    {
        var pos = ComponentDefinition.Define(
            "test.Pos",
            ComponentSchema.Create(("x", FieldSchema.F32), ("y", FieldSchema.F32)),
            track: true);
        var reg = BuildRegistry(pos);
        using var world = new World(reg);

        var leafInits = new[] { pos.Init() };
        var removedMsg = LifecycleMessage.Removed(pos);

        // Warm up chunk, free list, archetype cache, and message segment.
        for (var i = 0; i < 16; i++)
        {
            var e = world.Spawn(leafInits);
            world.Despawn(e);
        }
        world.Messages.EndStep();
        world.Messages.EndStep();

        var observed = 0;
        world.Observe = (kind, _, _) =>
        {
            if (kind == StructuralChangeKind.Despawn) observed++;
        };

        const int Runs = 5;
        var leafAlloc = Allocations.Measure(() =>
        {
            for (var i = 0; i < 64; i++)
            {
                var e = world.Spawn(leafInits);
                world.Despawn(e);
            }
        }, Runs);
        Assert.Equal(0L, leafAlloc);
        // One warm-up run plus the measured runs, 64 despawns each.
        Assert.Equal(64 * (Runs + 1), observed);
        Assert.Equal(0, world.AliveEntityCount);

        var (rf, re) = world.Messages.Live(removedMsg);
        Assert.Equal(64L * (Runs + 1), re - rf);

        // SceneId cleanup via cached SceneIdSlot on leaf Despawn.
        var tagged = world.Spawn(pos.Init(), CoreComponents.SceneId.Init("hero"));
        Assert.Equal(tagged, world.FindBySceneId("hero"));
        world.Despawn(tagged);
        Assert.Null(world.FindBySceneId("hero"));

        // Re-entrant Despawn inside Observe on non-leaf subtrees must not corrupt scratch list.
        var otherRoot = world.Spawn(pos.Init());
        var otherChild = world.Spawn(pos.Init(), CoreComponents.ChildOf.Init(("parent", otherRoot)));
        var root = world.Spawn(pos.Init());
        var childA = world.Spawn(pos.Init(), CoreComponents.ChildOf.Init(("parent", root)));
        var grandChild = world.Spawn(pos.Init(), CoreComponents.ChildOf.Init(("parent", childA)));

        var despawned = new List<Entity>();
        world.Observe = (kind, e, _) =>
        {
            if (kind != StructuralChangeKind.Despawn) return;
            despawned.Add(e);
            if (e == childA && world.Alive(otherRoot))
                world.Despawn(otherRoot);
        };

        world.Despawn(root);
        Assert.False(world.Alive(root));
        Assert.False(world.Alive(childA));
        Assert.False(world.Alive(grandChild));
        Assert.False(world.Alive(otherRoot));
        Assert.False(world.Alive(otherChild));
        Assert.Equal(5, despawned.Count);

        // Steady-state subtree Despawn reuses scratch list with zero allocations.
        world.Observe = null;
        var pWarm = world.Spawn(pos.Init());
        world.Spawn(pos.Init(), CoreComponents.ChildOf.Init(("parent", pWarm)));
        world.Despawn(pWarm);

        // One batch of 16 two-child subtrees per warm-up and measured run, spawned before measuring.
        var batches = new Entity[Runs + 1][];
        for (var b = 0; b < batches.Length; b++)
        {
            batches[b] = new Entity[16];
            for (var i = 0; i < batches[b].Length; i++)
            {
                var p = world.Spawn(pos.Init());
                world.Spawn(pos.Init(), CoreComponents.ChildOf.Init(("parent", p)));
                world.Spawn(pos.Init(), CoreComponents.ChildOf.Init(("parent", p)));
                batches[b][i] = p;
            }
        }
        var batch = 0;
        var subtreeAlloc = Allocations.Measure(() =>
        {
            var parents = batches[batch++];
            for (var i = 0; i < parents.Length; i++)
                world.Despawn(parents[i]);
        }, Runs);
        Assert.Equal(0L, subtreeAlloc);
        Assert.Equal(0, world.AliveEntityCount);
    }

    [Fact]
    public void ChangeFeedRecordsStructuralChangesWithoutAllocating()
    {
        var pos = ComponentDefinition.Define("test.Pos", ComponentSchema.Create(("x", FieldSchema.F32), ("y", FieldSchema.F32)));
        var reg = BuildRegistry(pos);
        using var world = new World(reg);
        var inits = new[] { pos.Init(), CoreComponents.SceneId.Init("hero") };

        void Churn(int pairs)
        {
            for (var i = 0; i < pairs; i++) world.Despawn(world.Spawn(inits));
        }

        long ChurnAlloc()
        {
            Churn(Icicle.Core.Protocol.ChangeFeed.Capacity);
            return Allocations.Measure(() => Churn(10_000));
        }

        var withoutFeed = ChurnAlloc();
        var feed = Icicle.Core.Protocol.ChangeFeed.For(world);
        Assert.Equal(withoutFeed, ChurnAlloc());

        var cursor = feed.Cursor;
        Churn(1);
        var records = feed.Read(cursor).Structural;
        Assert.Equal(["spawn", "despawn"], records.Select(r => r.Kind));
        Assert.All(records, r => Assert.Equal("hero", r.SceneId));
        Assert.All(records, r => Assert.Equal(["icicle.SceneId", "test.Pos"], r.Components.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void WorldArchetypeFastPathHandlesSinglePairOrderAndRequires()
    {
        var req = ComponentDefinition.Define("test.Req", ComponentSchema.Create(("v", FieldSchema.I32.Default(7))));
        var a = ComponentDefinition.Define("test.A", ComponentSchema.Create(("x", FieldSchema.F32)), requires: [req]);
        var b = ComponentDefinition.Define("test.B", ComponentSchema.Create(("y", FieldSchema.F32)));
        var reg = BuildRegistry(req, a, b);
        using var world = new World(reg);

        var rev0 = world.Revision;
        var e1 = world.Spawn(a.Init());
        Assert.True(world.Revision > rev0);
        Assert.Equal(7, (int)world.Get(e1, req)!["v"]!);

        var e2 = world.Spawn(a.Init(), b.Init());
        var e3 = world.Spawn(b.Init(), a.Init());
        Assert.True(world.TryLocate(e2, out var arch2, out _, out _));
        Assert.True(world.TryLocate(e3, out var arch3, out _, out _));
        Assert.Same(arch2, arch3);
        Assert.True(arch2.Has(req));
        Assert.Equal(7, (int)world.Get(e3, req)!["v"]!);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PosPod(float x, float y)
    {
        public float X = x;
        public float Y = y;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference EnqueueObjectSpawn(Commands cmd, ComponentDefinition labelComp)
    {
        var payload = new object();
        cmd.Spawn(labelComp.Init(payload));
        return new WeakReference(payload);
    }

    [Fact]
    public void CommandsSlabIsZeroAllocIsolatesCallerArrayResolvesTempsAndClearsRefs()
    {
        var pos = ComponentDefinition.Define<PosPod>(
            "test.PosPod",
            ComponentSchema.Create(("x", FieldSchema.F32), ("y", FieldSchema.F32)));
        var link = ComponentDefinition.Define(
            "test.Link",
            ComponentSchema.Create(("target", FieldSchema.EntityRef)));
        var tag = ComponentDefinition.DefineTag("test.Tag");
        var label = ComponentDefinition.DefineObject<object>("test.ObjLabel");
        var reg = BuildRegistry(pos, link, tag, label);
        using var world = new World(reg);
        var cmd = new Commands();

        var posDict = new Dictionary<string, object?>(StringComparer.Ordinal) { ["x"] = 3f, ["y"] = 4f };
        var spawnInits = new[] { pos.Init() };

        void RunBatch()
        {
            for (var i = 0; i < 32; i++)
            {
                var t = cmd.Spawn(spawnInits);
                var v = new PosPod(i, -i);
                cmd.Set(t, pos, in v);
                cmd.Insert(t, tag);
                cmd.Remove(t, tag);
                cmd.Despawn(t);
            }
            cmd.Replay(world);
        }

        // Warm up slabs, record list, archetypes, transitions, and chunks.
        Assert.Equal(0L, Allocations.Measure(RunBatch));
        Assert.Equal(0, world.AliveEntityCount);

        // Caller array mutation after Spawn must not alter recorded command.
        var mutable = new[] { pos.Init(posDict) };
        cmd.Spawn(mutable);
        mutable[0] = tag.Init();
        cmd.Replay(world);
        var only = Assert.Single(world.Roots());
        Assert.True(world.TryGet(only, pos, out var pVal));
        Assert.Equal(3f, pVal.X);
        Assert.Equal(4f, pVal.Y);
        Assert.Null(world.Get(only, tag));
        world.Despawn(only);

        // In-place temp entity resolution respects Mark() slice boundaries.
        var a0 = cmd.Spawn(pos.Init());
        cmd.Spawn(link.Init(("target", a0)));
        cmd.Mark();
        var b0 = cmd.Spawn(pos.Init());
        cmd.Spawn(link.Init(("target", b0)));
        cmd.Replay(world);
        var roots = world.Roots();
        Assert.Equal(4, roots.Count);
        Assert.Equal(roots[0], (Entity)world.Get(roots[1], link)!["target"]!);
        Assert.Equal(roots[2], (Entity)world.Get(roots[3], link)!["target"]!);

        // Clear drops object references stored in the init slab.
        var weak = EnqueueObjectSpawn(cmd, label);
        cmd.Clear();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        Assert.False(weak.IsAlive);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TelemetryPod(uint seq, float x, float y, uint flags)
    {
        public uint Seq = seq;
        public float X = x;
        public float Y = y;
        public uint Flags = flags;
    }

    [Fact]
    public void MessageStoreTypedReadEntitiesDrainCountAndSegmentPoolWorkWithZeroAlloc()
    {
        var plainDef = MessageDefinition.Define<TelemetryPod>(
            "test.Telemetry",
            ComponentSchema.Create(
                ("seq", FieldSchema.U32),
                ("x", FieldSchema.F32),
                ("y", FieldSchema.F32),
                ("flags", FieldSchema.U32)));
        var maskedDef = MessageDefinition.Define<TelemetryPod>(
            "test.MaskedTelemetry",
            ComponentSchema.Create(
                ("seq", FieldSchema.U32.Default(42u)),
                ("x", FieldSchema.F32.Default(1.5f)),
                ("y", FieldSchema.F32),
                ("flags", FieldSchema.U32.Default(7u))));
        var partialDef = MessageDefinition.Define(
            "test.Partial",
            ComponentSchema.Create(("a", FieldSchema.I32), ("b", FieldSchema.I32)));
        var tracked = ComponentDefinition.Define(
            "test.Tracked",
            ComponentSchema.Create(("v", FieldSchema.I32)),
            track: true);
        var addedDef = LifecycleMessage.Added(tracked);

        using var store = new MessageStore([plainDef, maskedDef, partialDef, addedDef]);

        // Span across multiple 16 KiB segments (1024 TelemetryPod per segment).
        const int count = 2500;
        for (var i = 0; i < count; i++)
        {
            var m = new TelemetryPod((uint)i, i * 0.5f, -i * 0.25f, (uint)(i & 15));
            store.Write(plainDef, in m);
            store.Write(maskedDef, in m);
        }

        // Partial window crossing segment boundary (clamped bounds included).
        var plainCheck = 0L;
        var expectedSeq = 1020u;
        foreach (var item in store.Read(plainDef, 1020, 2060))
        {
            Assert.Equal(expectedSeq, item.Seq);
            Assert.Equal(expectedSeq * 0.5f, item.X);
            Assert.Equal(-expectedSeq * 0.25f, item.Y);
            Assert.Equal(expectedSeq & 15u, item.Flags);
            expectedSeq++;
            plainCheck++;
        }
        Assert.Equal(1040L, plainCheck);

        // FullMask XOR fallback path matches written values.
        expectedSeq = 1020u;
        foreach (var item in store.Read(maskedDef, 1020, 1030))
        {
            Assert.Equal(expectedSeq, item.Seq);
            Assert.Equal(expectedSeq * 0.5f, item.X);
            Assert.Equal(expectedSeq & 15u, item.Flags);
            expectedSeq++;
        }

        // Re-iterating the returned enumerable restarts cleanly.
        var reader = new MessageReader(store, plainDef);
        reader.BeginWindow();
        Assert.Throws<InvalidOperationException>(() => reader.Read<int>());
        Assert.False(reader.WasIterated);

        _ = reader.Read<TelemetryPod>();
        Assert.True(reader.WasIterated);
        var sum1 = 0UL;
        var sum2 = 0UL;
        Assert.Equal(0L, Allocations.Measure(() =>
        {
            var typedEnum = reader.Read<TelemetryPod>();
            sum1 = 0UL;
            foreach (var item in typedEnum) sum1 += item.Seq;
            sum2 = 0UL;
            foreach (var item in typedEnum) sum2 += item.Seq;
        }));
        Assert.Equal((ulong)(count - 1) * count / 2UL, sum1);
        Assert.Equal(sum1, sum2);

        // Second BeginWindow has empty window -> DrainCount returns 0.
        reader.BeginWindow();
        Assert.Equal(0L, reader.DrainCount());
        Assert.True(reader.WasIterated);

        // ReadEntities + DrainCount across multiple segments with zero allocations.
        var reg = BuildRegistry(tracked);
        using var world = new World(reg);
        var entReader = new MessageReader(world.Messages, addedDef);
        var countReader = new MessageReader(world.Messages, addedDef);
        var spawned = new Entity[2200];
        var init = new[] { tracked.Init() };
        for (var i = 0; i < spawned.Length; i++) spawned[i] = world.Spawn(init);

        entReader.BeginWindow();
        countReader.BeginWindow();
        var seen = 0;
        var mismatches = 0;
        var drained = 0L;
        Assert.Equal(0L, Allocations.Measure(() =>
        {
            seen = 0;
            mismatches = 0;
            foreach (var e in entReader.ReadEntities())
            {
                if (e != spawned[seen++]) mismatches++;
            }
            drained = countReader.DrainCount();
        }));
        Assert.Equal(0, mismatches);
        Assert.Equal(spawned.Length, seen);
        Assert.Equal(spawned.Length, drained);
        Assert.True(entReader.WasIterated);
        Assert.True(countReader.WasIterated);

        // Dynamic Read still works when upcast to MessageDefinition.
        var (mf, _) = store.Live(maskedDef);
        var firstMasked = store.Read((MessageDefinition)maskedDef, mf, mf + 1).Single();
        Assert.Equal(0u, (uint)firstMasked["seq"]!);
        Assert.Equal(0f, (float)firstMasked["x"]!);
        Assert.Equal(0u, (uint)firstMasked["flags"]!);

        // Segment retirement over pool cap + pooled segment reuse clears slots on partial Write(dict).
        const int partialCount = 4096;
        var both = new Dictionary<string, object?>(StringComparer.Ordinal) { ["a"] = 11, ["b"] = 99 };
        for (var i = 0; i < partialCount; i++) store.Write(partialDef, both);
        store.EndStep();
        store.EndStep(); // All previous segments retired (some pooled, rest freed).

        var onlyA = new Dictionary<string, object?>(StringComparer.Ordinal) { ["a"] = 5 };
        store.Write(partialDef, onlyA);
        var (pf, pe) = store.Live(partialDef);
        var rec = Assert.Single(store.Read(partialDef, pf, pe));
        Assert.Equal(5, (int)rec["a"]!);
        Assert.Equal(0, (int)rec["b"]!);

        // Expire >32 segments so compaction and pool cap both execute without leak/crash on Dispose.
        for (var i = 0; i < 40_000; i++)
        {
            var m = new TelemetryPod((uint)i, 0f, 0f, 0u);
            store.Write(plainDef, in m);
        }
        store.EndStep();
        var extra = new TelemetryPod(1u, 0f, 0f, 0u);
        store.Write(plainDef, in extra);
        store.EndStep();
        var (lf, le) = store.Live(plainDef);
        Assert.Equal(1L, le - lf);
        foreach (var item in store.Read(plainDef, lf, le)) Assert.Equal(1u, item.Seq);
    }

    [Fact]
    public async Task ThrowingWakeHookDoesNotTurnASuccessfulLoadIntoAFailure()
    {
        var kind = AssetKindDefinition.DefineSync("test.blob", static (bytes, _) => Encoding.UTF8.GetString(bytes), extensions: [".blob"]);
        var mem = MemoryAssetSource.FromText("test.mem", new Dictionary<string, string> { ["a.blob"] = "v1" });
        var warnings = new List<string>();
        using var store = new AssetStore(BuildRegistry(kind, mem), warn: warnings.Add, workQueued: static () => throw new InvalidOperationException("wake"));

        var h = store.Load("test.blob:a.blob");
        await store.SettledAsync();
        store.ApplyPending();

        Assert.Equal(AssetState.Ready, store.GetState(new AssetHandle(h)));
        Assert.Equal("v1", store.GetData<string>(h));
        Assert.Contains("wake", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThrowingWakeHookAfterAnAsyncLoadIsReportedAndDoesNotFailSettlement()
    {
        var kind = AssetKindDefinition.DefineAsync("test.blob", static async (bytes, _) =>
        {
            await Task.Yield();
            return Encoding.UTF8.GetString(bytes);
        }, extensions: [".blob"]);
        var mem = MemoryAssetSource.FromText("test.mem", new Dictionary<string, string> { ["a.blob"] = "v1" });
        var warnings = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var store = new AssetStore(BuildRegistry(kind, mem), warn: warnings.Enqueue, workQueued: static () => throw new InvalidOperationException("wake"));

        var h = store.Load("test.blob:a.blob");
        await store.SettledAsync();
        store.ApplyPending();

        Assert.Equal("v1", store.GetData<string>(h));
        Assert.Contains("wake", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadsAndReleasesCommitInRequestOrderWhicheverDecodeFinishesFirst()
    {
        var gates = new Dictionary<string, TaskCompletionSource>
        {
            ["first"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ["second"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var kind = AssetKindDefinition.DefineAsync<string>("test.blob", async (bytes, _) =>
        {
            var text = Encoding.UTF8.GetString(bytes);
            if (gates.TryGetValue(text, out var gate)) await gate.Task;
            return text;
        });
        var mem = MemoryAssetSource.FromText("test.mem", new Dictionary<string, string>
        {
            ["old.blob"] = "old",
            ["first.blob"] = "first",
            ["second.blob"] = "second",
        });
        using var queued = new SemaphoreSlim(0);
        using var store = new AssetStore(BuildRegistry(kind, mem), workQueued: () => queued.Release());

        // "first" already has the lowest handle, so handle order and request order differ below.
        var first = store.Create("test.blob:first.blob", "placeholder");
        var old = store.Load("test.blob:old.blob");
        await queued.WaitAsync();
        store.ApplyPending();
        var cursor = store.Changes.End;

        store.Release("test.blob:old.blob");
        store.Reload("test.blob:first.blob");
        var second = store.Load("test.blob:second.blob");
        gates["second"].SetResult();
        await queued.WaitAsync();
        gates["first"].SetResult();
        await queued.WaitAsync();
        Assert.Equal(3, store.ApplyPending());

        Assert.Equal(
            [(old, "released"), (first, "reloaded"), (second, "loaded")],
            store.Changes.ReadSince(cursor).Records.Select(static c => (c.Handle, c.Event)));
    }

    [Fact]
    public async Task AssetStoreLockFreeGetDataHandlesLifecycleReloadAndConcurrency()
    {
        var kind = AssetKindDefinition.DefineSync(
            "test.blob",
            static (bytes, _) => Encoding.UTF8.GetString(bytes),
            extensions: [".blob"]);
        var mem = MemoryAssetSource.FromText("test.mem", new Dictionary<string, string>
        {
            ["a.blob"] = "v1",
        });
        var reg = BuildRegistry(kind, mem);
        using var store = new AssetStore(reg);

        Assert.Null(store.GetData(0u));
        Assert.Null(store.GetData<string>(0u));
        Assert.Null(store.GetData<string>(999u));

        var h = store.Load("test.blob:a.blob");
        var missing = store.Load("test.blob:missing.blob");
        Assert.Null(store.GetData<string>(h)); // Still Loading before ApplyPending.
        await store.SettledAsync();
        Assert.Null(store.GetData<string>(h)); // Queued, not yet applied.

        store.ApplyPending();
        Assert.Equal("v1", store.GetData<string>(h));
        Assert.Equal("v1", store.GetData(h));
        Assert.Null(store.GetData<object[]>(h)); // Wrong type returns null.
        Assert.Null(store.GetData(missing)); // Failed returns null.

        // Zero-allocation read in steady state.
        Assert.Equal(0L, Allocations.Measure(() =>
        {
            for (var i = 0; i < 256; i++)
            {
                if (store.GetData<string>(h) is null) throw new InvalidOperationException();
            }
        }));

        // Concurrent readers during repeated reload + ApplyPending observe only complete values.
        using var cts = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var v = store.GetData<string>(h);
                Assert.True(v is not null && v.StartsWith("v", StringComparison.Ordinal));
            }
        })).ToArray();

        for (var i = 2; i <= 25; i++)
        {
            store.Replace("test.blob:a.blob", $"v{i}");
            store.ApplyPending();
        }
        cts.Cancel();
        await Task.WhenAll(readers);
        Assert.Equal("v25", store.GetData<string>(h));

        // Release hides data once ApplyPending commits.
        Assert.True(store.Release("test.blob:a.blob"));
        Assert.Equal("v25", store.GetData<string>(h));
        store.ApplyPending();
        Assert.Null(store.GetData(h));
        Assert.Null(store.GetData<string>(h));
    }

    [Fact]
    public async Task AnimationBindAndApplyPreservesBitExactHashAndClipRecordSemantics()
    {
        var j0 = AnimationCodec.TargetId("Root/J0");
        var j1 = AnimationCodec.TargetId("Root/J1");
        var j2 = AnimationCodec.TargetId("Root/J2");
        var s45 = MathF.Sin(MathF.PI / 8f);
        var c45 = MathF.Cos(MathF.PI / 8f);

        var clipA = new AnimationClipData(
            [
                new AnimationChannelData(j0, "translation", [0f, 1f], [0f, 0f, 0f, 2f, 4f, -2f]),
                new AnimationChannelData(j0, "rotation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, s45, 0f, c45]),
                new AnimationChannelData(j1, "translation", [0f, 1f], [1f, 0f, 0f, 1f, 3f, 0f]),
                new AnimationChannelData(j2, "scale", [0f, 1f], [1f, 1f, 1f, 2f, 2f, 2f]),
            ],
            Duration: 1f);
        var clipB = new AnimationClipData(
            [
                new AnimationChannelData(j0, "translation", [0f, 1f], [4f, 0f, 2f, 4f, 2f, 2f]),
                new AnimationChannelData(j0, "rotation", [0f, 1f], [0f, 0f, s45, c45, s45, 0f, 0f, c45]),
                new AnimationChannelData(j1, "translation", [0f, 1f], [-1f, 2f, 0f, 3f, 2f, 0f]),
            ],
            Duration: 1f);

        async Task<(string Hash, AnimationClip ClipA)> RunAsync(ExecutorMode mode, int workers)
        {
            var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
            {
                ["a.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clipA)),
                ["b.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clipB)),
            });
            var srcPlugin = new PluginDefinition("test.anim.src", register: [mem]);
            var host = new MultithreadedHost(coreBudget: Math.Max(4, workers));
            await using var app = App.Create(new AppOptions(
                Plugins: [AnimationPlugin.Instance, srcPlugin],
                Mode: AppMode.Play,
                Host: host,
                ExecutorMode: mode,
                Workers: workers));
            await app.StartAsync();

            var hA = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:a.anim");
            var hB = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:b.anim");
            await app.Assets.SettledAsync();

            // Multiple players: single-slot, multi-slot crossfade, idle player, plus unbound orphan target.
            uint[] jointIds = [j0, j1, j2];
            for (var p = 0; p < 12; p++)
            {
                var root = app.World.Spawn(
                    CoreComponents.Transform.Init(),
                    AnimationComponents.AnimationPlayer.Init());
                for (var j = 0; j < jointIds.Length; j++)
                {
                    app.World.Spawn(
                        CoreComponents.Transform.Init(),
                        CoreComponents.ChildOf.Init(("parent", root)),
                        AnimationComponents.AnimationTarget.Init(("id", jointIds[j])));
                }
                if (p % 3 == 0)
                {
                    AnimationCodec.Play(app.World, root, hA, slot: 0, mode: "loop", speed: 1f, weight: 1f);
                }
                else if (p % 3 == 1)
                {
                    AnimationCodec.Play(app.World, root, hA, slot: 0, mode: "loop", speed: 1f, weight: 0.6f);
                    AnimationCodec.Play(app.World, root, hB, slot: 1, mode: "loop", speed: 0.75f, weight: 0.4f);
                }
            }
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                AnimationComponents.AnimationTarget.Init(("id", j0)));

            for (var step = 0; step < 5; step++) app.Step(0.125);
            var hash = WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash;
            var loaded = app.Assets.GetData<AnimationClip>(hA)!;
            return (hash, loaded);
        }

        var (singleHash, loadedA) = await RunAsync(ExecutorMode.Single, 1);
        var (parallelHash, _) = await RunAsync(ExecutorMode.Parallel, 4);
        Assert.Equal("16b95d508b6da43f", singleHash);
        Assert.Equal(singleHash, parallelHash);

        // Clip record equality/hash code must not drift after populating internal channel cache,
        // and `with { Channels = ... }` must not reuse stale cached channels.
        var freshSame = new AnimationClip(loadedA.Duration, loadedA.Channels, loadedA.TargetPaths);
        Assert.Equal(freshSame, loadedA);
        Assert.Equal(freshSame.GetHashCode(), loadedA.GetHashCode());

        var modified = loadedA with { Channels = [] };
        var plugin = new PluginDefinition("test.anim.mod");
        await using var checkApp = App.Create(new AppOptions(Plugins: [AnimationPlugin.Instance, plugin], Mode: AppMode.Play));
        await checkApp.StartAsync();
        var hm = checkApp.Assets.Create($"{AnimationCodec.ClipKind.Id}:#mod", modified);
        var r = checkApp.World.Spawn(CoreComponents.Transform.Init(), AnimationComponents.AnimationPlayer.Init());
        var c = checkApp.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", r)),
            AnimationComponents.AnimationTarget.Init(("id", j0)));
        AnimationCodec.Play(checkApp.World, r, hm, slot: 0, mode: "loop", speed: 1f, weight: 1f);
        checkApp.Step(0.5);
        Assert.True(checkApp.World.TryGet(c, CoreComponents.Transform, out var tr));
        Assert.Equal(System.Numerics.Vector3.Zero, tr.Translation);
    }

    [Fact]
    public async Task WorldStreamingSteadyStateAvoidsMatrixAllocationsAndTracksBudgetedUnloadCount()
    {
        var sb = new StringBuilder();
        sb.AppendLine("id = \"ws10000001\"");
        sb.AppendLine("format = \"icicle.scene@1\"");
        sb.AppendLine("[components]");
        sb.AppendLine("\"icicle.Transform\" = 1");
        for (var i = 0; i < 10; i++)
        {
            sb.AppendLine("[[entities]]");
            sb.AppendLine($"id = \"e_{i}\"");
            sb.AppendLine("[entities.components.\"icicle.Transform\"]");
            sb.AppendLine($"translation = [{i}.0, 0.0, 0.0]");
        }

        var mem = MemoryAssetSource.FromText("test.stream.hot", new Dictionary<string, string>
        {
            ["Assets/Zone.scene"] = sb.ToString(),
        });
        var srcPlugin = new PluginDefinition("test.stream.hot.plugin", register: [mem]);
        await using var app = App.Create(new AppOptions(Plugins: [WorldStreamingPlugin.Instance, srcPlugin]));
        await app.StartAsync();

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 4u),
            ("maxSpawnEntitiesPerStep", 64u),
            ("maxDespawnEntitiesPerStep", 3u),
            ("editModeStream", false));

        // 4 StreamingSources + 32 idle SubScenes with empty scene ref to isolate MatrixOf steady-state allocations.
        var mover = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());
        for (var i = 1; i < 4; i++)
        {
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { i * 100f, 0f, 0f })),
                WorldStreamingComponents.StreamingSource.Init());
        }
        for (var i = 0; i < 32; i++)
        {
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { i * 50f, 10f, 0f })),
                VolumeComponents.Volume.Init(),
                WorldStreamingComponents.SubScene.Init(("scene", ""), ("loadRadius", 10f), ("unloadRadius", 20f)));
        }

        // Warm up steady-state caches, archetypes, and SubSceneState sync.
        for (var i = 0; i < 4; i++) app.Step(1.0 / 60.0);

        // Without MatrixOf allocations, 32 SubScenes + 4 Sources stay well under 2 KB per Step (was ~30+ KB).
        var steadyAlloc = Allocations.Measure(() => app.Step(1.0 / 60.0), runs: 5);
        Assert.True(steadyAlloc < 2048, $"Expected steady-state streaming step to avoid MatrixOf allocations (< 2048 B), got {steadyAlloc} B.");

        // Verify budgeted unload tracks exact remaining count in O(1) via job.RemainingIndex + 1.
        var zone = app.World.Spawn(
            CoreComponents.SceneId.Init("zone"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:ws10000001"), ("loadRadius", 20f), ("unloadRadius", 30f)));
        for (var i = 0; i < 5; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        Assert.Equal("loaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(10u, (uint)app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["spawnedEntities"]!);

        app.World.Insert(mover, CoreComponents.Transform.Init(("translation", new[] { -500f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(7u, (uint)app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["spawnedEntities"]!);
        app.Step(1.0 / 60.0);
        Assert.Equal(4u, (uint)app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["spawnedEntities"]!);
        app.Step(1.0 / 60.0);
        Assert.Equal(1u, (uint)app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["spawnedEntities"]!);
        app.Step(1.0 / 60.0);
        Assert.Equal("unloaded", app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal(0u, (uint)app.World.Get(zone, WorldStreamingComponents.SubSceneState)!["spawnedEntities"]!);
    }
}
