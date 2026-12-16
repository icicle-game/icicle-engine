using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Cli.Bench;

public static partial class MicroBenchmarkRegistry
{
    private static readonly double CoreTicksToMs = 1000.0 / Stopwatch.Frequency;

    [StructLayout(LayoutKind.Sequential)]
    private struct Vec4Pod(float x, float y, float z, float w)
    {
        public float X = x;
        public float Y = y;
        public float Z = z;
        public float W = w;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BenchMessagePod(uint seq, float x, float y, uint flags)
    {
        public uint Seq = seq;
        public float X = x;
        public float Y = y;
        public uint Flags = flags;
    }

    private static readonly ComponentSchema Vec4Schema = ComponentSchema.Create(
        ("x", FieldSchema.F32),
        ("y", FieldSchema.F32),
        ("z", FieldSchema.F32),
        ("w", FieldSchema.F32));

    private static readonly ComponentDefinition<Vec4Pod> PosDef = ComponentDefinition.Define<Vec4Pod>("bench.Pos", Vec4Schema);
    private static readonly ComponentDefinition<Vec4Pod> VelDef = ComponentDefinition.Define<Vec4Pod>("bench.Vel", Vec4Schema);
    private static readonly ComponentDefinition<Vec4Pod> AccDef = ComponentDefinition.Define<Vec4Pod>("bench.Acc", Vec4Schema);

    private static readonly ComponentDefinition PeerLinkDef = ComponentDefinition.Define(
        "bench.PeerLink",
        ComponentSchema.Create(("target", FieldSchema.EntityRef)));

    private static readonly ComponentDefinition[] TagDefs = CreateTagDefs(12);

    private static readonly MessageDefinition<BenchMessagePod> BenchMsgDef = MessageDefinition.Define<BenchMessagePod>(
        "bench.Telemetry",
        ComponentSchema.Create(
            ("seq", FieldSchema.U32),
            ("x", FieldSchema.F32),
            ("y", FieldSchema.F32),
            ("flags", FieldSchema.U32)));

    private static readonly ComponentDefinition PaintDef = ComponentDefinition.Define(
        "bench.Paint",
        ComponentSchema.Create(("mat", FieldSchema.AssetRef("bench.material"))));

    private static readonly PluginDefinition BenchOverridesPlugin = new(
        "bench.scene.overrides",
        register:
        [
            AssetKindDefinition.DefineSync("bench.material", static (bytes, _) => bytes.Length, extensions: [".material"]),
            PaintDef,
            MemoryAssetSource.FromText("bench.mem", new Dictionary<string, string>
            {
                ["Assets/Paint.material"] = "id = \"bm00000001\"\n",
            }),
        ]);

    private static readonly PluginDefinition BenchComponentsPlugin = new(
        "bench.ecs.components",
        register: BuildComponentRegistrations());

    private static ComponentDefinition[] CreateTagDefs(int count)
    {
        var tags = new ComponentDefinition[count];
        for (var i = 0; i < count; i++)
            tags[i] = ComponentDefinition.DefineTag($"bench.Tag{i}");
        return tags;
    }

    private static IRegistrable[] BuildComponentRegistrations()
    {
        var items = new IRegistrable[4 + TagDefs.Length];
        items[0] = PosDef;
        items[1] = VelDef;
        items[2] = AccDef;
        items[3] = PeerLinkDef;
        for (var i = 0; i < TagDefs.Length; i++)
            items[4 + i] = TagDefs[i];
        return items;
    }

    private static World CreateBenchWorld()
    {
        var assembled = App.Assemble([BenchComponentsPlugin]);
        return new World(assembled.Registry);
    }

    private static void DisposeAppSync(App app) =>
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();

    static partial void AddCoreBenchmarks(List<MicroBenchmarkSpec> list)
    {
        MicroBenchmarkSpec spawnDespawn = null!;
        spawnDespawn = new MicroBenchmarkSpec(
            Id: "ecs.spawn-despawn",
            Category: "ecs",
            Description: "Bulk Entity spawn and swap-remove despawn cycles across two POD components",
            Unit: "entities/s",
            SmokeScale: "2,000 entities/iter",
            HeavyScale: "100,000 entities/iter",
            ExtremeScale: "500,000 entities/iter",
            Run: (tier, warmup, iterations, _, ct) => RunSpawnDespawn(spawnDespawn, tier, warmup, iterations, ct));
        list.Add(spawnDespawn);

        MicroBenchmarkSpec queryIterate = null!;
        queryIterate = new MicroBenchmarkSpec(
            Id: "ecs.query-iterate",
            Category: "ecs",
            Description: "Chunked Span<T> kinetic integration across 3 POD components via ForEachChunk",
            Unit: "entities/s",
            SmokeScale: "4,000 entities/step",
            HeavyScale: "250,000 entities/step",
            ExtremeScale: "1,000,000 entities/step",
            Run: (tier, warmup, iterations, _, ct) => RunQueryIterate(queryIterate, tier, warmup, iterations, ct));
        list.Add(queryIterate);

        MicroBenchmarkSpec archetypeFragment = null!;
        archetypeFragment = new MicroBenchmarkSpec(
            Id: "ecs.archetype-fragment",
            Category: "ecs",
            Description: "Query iteration across archetypes fragmented by 12 tag bits",
            Unit: "entities/s",
            SmokeScale: "64x16 (1,024) entities",
            HeavyScale: "1,024x64 (65,536) entities",
            ExtremeScale: "4,096x64 (262,144) entities",
            Run: (tier, warmup, iterations, _, ct) => RunArchetypeFragment(archetypeFragment, tier, warmup, iterations, ct));
        list.Add(archetypeFragment);

        MicroBenchmarkSpec parallelExecutor = null!;
        parallelExecutor = new MicroBenchmarkSpec(
            Id: "ecs.parallel-executor",
            Category: "ecs",
            Description: "App step scaling with ParallelExecutor and ParallelQuery vs single-thread baseline",
            Unit: "entities/s",
            SmokeScale: "4,000 entities",
            HeavyScale: "200,000 entities",
            ExtremeScale: "1,000,000 entities",
            Run: (tier, warmup, iterations, threads, ct) => RunParallelExecutor(parallelExecutor, tier, warmup, iterations, threads, ct));
        list.Add(parallelExecutor);

        MicroBenchmarkSpec commandsStorm = null!;
        commandsStorm = new MicroBenchmarkSpec(
            Id: "ecs.commands-storm",
            Category: "ecs",
            Description: "Deferred spawn, Set<T>, insert, remove, and despawn commands replayed at Sync Point",
            Unit: "commands/s",
            SmokeScale: "1,000 cmds/step",
            HeavyScale: "50,000 cmds/step",
            ExtremeScale: "250,000 cmds/step",
            Run: (tier, warmup, iterations, _, ct) => RunCommandsStorm(commandsStorm, tier, warmup, iterations, ct));
        list.Add(commandsStorm);

        MicroBenchmarkSpec hierarchyTransform = null!;
        hierarchyTransform = new MicroBenchmarkSpec(
            Id: "ecs.hierarchy-transform",
            Category: "ecs",
            Description: "Deep and wide Hierarchy transform propagation mutating roots and mid-level nodes",
            Unit: "nodes/s",
            SmokeScale: "1,024 nodes",
            HeavyScale: "50,000 nodes",
            ExtremeScale: "250,000 nodes",
            Run: (tier, warmup, iterations, threads, ct) => RunHierarchyTransform(hierarchyTransform, tier, warmup, iterations, threads, ct));
        list.Add(hierarchyTransform);

        MicroBenchmarkSpec messageBus = null!;
        messageBus = new MicroBenchmarkSpec(
            Id: "ecs.message-bus",
            Category: "ecs",
            Description: "POD MessageStore.Write<T>, Read enumeration, and EndStep segment reclamation",
            Unit: "messages/s",
            SmokeScale: "2,000 msgs/step",
            HeavyScale: "200,000 msgs/step",
            ExtremeScale: "1,000,000 msgs/step",
            Run: (tier, warmup, iterations, _, ct) => RunMessageBus(messageBus, tier, warmup, iterations, ct));
        list.Add(messageBus);

        MicroBenchmarkSpec worldHash = null!;
        worldHash = new MicroBenchmarkSpec(
            Id: "ecs.world-hash",
            Category: "ecs",
            Description: "Canonical WorldHasher.Compute over hierarchical entities with symmetric components",
            Unit: "entities/s",
            SmokeScale: "256 entities",
            HeavyScale: "8,192 entities",
            ExtremeScale: "32,768 entities",
            Run: (tier, warmup, iterations, _, ct) => RunWorldHash(worldHash, tier, warmup, iterations, ct));
        list.Add(worldHash);

        MicroBenchmarkSpec sceneOverridesScan = null!;
        sceneOverridesScan = new MicroBenchmarkSpec(
            Id: "ecs.scene-overrides-scan",
            Category: "ecs",
            Description: "WorldHasher.Compute plus AssetReferrers.GetReferences over entities whose Scene Overrides reference an Asset by path",
            Unit: "entities/s",
            SmokeScale: "100 entities",
            HeavyScale: "1,000 entities",
            ExtremeScale: "10,000 entities",
            Run: (tier, warmup, iterations, _, ct) => RunSceneOverridesScan(sceneOverridesScan, tier, warmup, iterations, ct));
        list.Add(sceneOverridesScan);

        MicroBenchmarkSpec changeFeedRpc = null!;
        changeFeedRpc = new MicroBenchmarkSpec(
            Id: "ecs.change-feed-rpc",
            Category: "ecs",
            Description: "Structural/component mutations under ChangeFeed.Capacity plus JSON-RPC world.changes and world.query",
            Unit: "mutations/s",
            SmokeScale: "256 mutations/step",
            HeavyScale: "5,000 mutations/step",
            ExtremeScale: "19,000 mutations/step",
            Run: (tier, warmup, iterations, _, ct) => RunChangeFeedRpc(changeFeedRpc, tier, warmup, iterations, ct));
        list.Add(changeFeedRpc);
    }

    private static BenchCaseResult RunSpawnDespawn(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (count, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (2_000, 1, 5),
            BenchTier.Heavy => (100_000, 1, 5),
            _ => (500_000, 1, 3),
        };

        using var world = CreateBenchWorld();
        var entities = new Entity[count];
        var inits = new[] { PosDef.Init(), VelDef.Init() };

        return BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: count,
            step: _ =>
            {
                for (var i = 0; i < count; i++)
                    entities[i] = world.Spawn(inits);
                for (var i = 0; i < count; i++)
                    world.Despawn(entities[i]);
            },
            counters: new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["entities"] = count,
            },
            ct: ct);
    }

    private static BenchCaseResult RunQueryIterate(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (count, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (4_000, 2, 10),
            BenchTier.Heavy => (250_000, 2, 10),
            _ => (1_000_000, 2, 10),
        };

        using var world = CreateBenchWorld();
        var inits = new[] { PosDef.Init(), VelDef.Init(), AccDef.Init() };
        for (var i = 0; i < count; i++)
        {
            var e = world.Spawn(inits);
            var f = (i & 1023) * 0.01f;
            world.Set(e, PosDef, new Vec4Pod(f, f * 0.5f, -f, 1f));
            world.Set(e, VelDef, new Vec4Pod(0.5f, -0.25f, 0.125f, 0.999f));
            world.Set(e, AccDef, new Vec4Pod(0.01f, -9.81f * 0.001f, 0.02f, 0f));
        }

        var query = world.Query(new QuerySpec([
            QueryTerm.Write(PosDef),
            QueryTerm.Write(VelDef),
            QueryTerm.Read(AccDef),
        ]));

        const float dt = 1f / 60f;
        double checksum = 0.0;

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: count,
            step: _ =>
            {
                var accSum = 0.0;
                query.Begin();
                query.ForEachChunk((chunk, from, to) =>
                {
                    var arch = chunk.Archetype;
                    var pos = chunk.GetColumn(arch.GetSlot(PosDef)).AsSpan<Vec4Pod>();
                    var vel = chunk.GetColumn(arch.GetSlot(VelDef)).AsSpan<Vec4Pod>();
                    var acc = chunk.GetColumn(arch.GetSlot(AccDef)).AsSpan<Vec4Pod>();
                    for (var i = from; i < to; i++)
                    {
                        ref var v = ref vel[i];
                        ref readonly var a = ref acc[i];
                        v.X = (v.X + a.X * dt) * v.W;
                        v.Y = (v.Y + a.Y * dt) * v.W;
                        v.Z = (v.Z + a.Z * dt) * v.W;
                        ref var p = ref pos[i];
                        p.X += v.X * dt;
                        p.Y += v.Y * dt;
                        p.Z += v.Z * dt;
                    }
                    if (to > from)
                        accSum += pos[from].X;
                });
                checksum = accSum;
            },
            ct: ct);

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["entities"] = count,
                ["checksum"] = checksum,
            },
        };
    }

    private static BenchCaseResult RunArchetypeFragment(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (archetypes, perArchetype, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (64, 16, 2, 10),
            BenchTier.Heavy => (1_024, 64, 2, 10),
            _ => (4_096, 64, 2, 8),
        };

        var totalEntities = archetypes * perArchetype;
        using var world = CreateBenchWorld();
        var initBuf = new List<ComponentInit>(2 + TagDefs.Length);

        for (var mask = 0; mask < archetypes; mask++)
        {
            initBuf.Clear();
            initBuf.Add(PosDef.Init());
            initBuf.Add(VelDef.Init());
            for (var bit = 0; bit < TagDefs.Length; bit++)
            {
                if ((mask & (1 << bit)) != 0)
                    initBuf.Add(TagDefs[bit].Init());
            }
            var inits = initBuf.ToArray();
            for (var j = 0; j < perArchetype; j++)
            {
                var e = world.Spawn(inits);
                world.Set(e, VelDef, new Vec4Pod(0.1f + (mask & 7) * 0.01f, -0.05f, 0.02f, 1f));
            }
        }

        var query = world.Query(new QuerySpec([
            QueryTerm.Write(PosDef),
            QueryTerm.Read(VelDef),
        ]));

        const float dt = 1f / 60f;
        var visitedChunks = 0;

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: totalEntities,
            step: _ =>
            {
                var chunks = 0;
                query.Begin();
                query.ForEachChunk((chunk, from, to) =>
                {
                    var arch = chunk.Archetype;
                    var pos = chunk.GetColumn(arch.GetSlot(PosDef)).AsSpan<Vec4Pod>();
                    var vel = chunk.GetColumn(arch.GetSlot(VelDef)).AsSpan<Vec4Pod>();
                    for (var i = from; i < to; i++)
                    {
                        ref var p = ref pos[i];
                        ref readonly var v = ref vel[i];
                        p.X += v.X * dt;
                        p.Y += v.Y * dt;
                        p.Z += v.Z * dt;
                    }
                    chunks++;
                });
                visitedChunks = chunks;
            },
            ct: ct);

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["archetypes"] = archetypes,
                ["entitiesPerArchetype"] = perArchetype,
                ["entities"] = totalEntities,
                ["chunks"] = visitedChunks,
            },
        };
    }

    private static void IntegrateParallelSlices(IReadOnlyList<QuerySlice> slices)
    {
        const float dt = 1f / 60f;
        for (var s = 0; s < slices.Count; s++)
        {
            var slice = slices[s];
            if (slice.From >= slice.To) continue;
            var arch = slice.Archetype;
            var chunk = slice.Chunk;
            var pos = chunk.GetColumn(arch.GetSlot(PosDef)).AsSpan<Vec4Pod>();
            var vel = chunk.GetColumn(arch.GetSlot(VelDef)).AsSpan<Vec4Pod>();
            var acc = chunk.GetColumn(arch.GetSlot(AccDef)).AsSpan<Vec4Pod>();
            for (var i = slice.From; i < slice.To; i++)
            {
                ref var p = ref pos[i];
                ref var v = ref vel[i];
                ref readonly var a = ref acc[i];
                // Four short spring substeps keep per-entity math heavy enough to expose multi-core scaling.
                for (var sub = 0; sub < 4; sub++)
                {
                    var dx = a.X - p.X;
                    var dy = a.Y - p.Y;
                    var dz = a.Z - p.Z;
                    var invDist = 1f / MathF.Sqrt(dx * dx + dy * dy + dz * dz + 0.25f);
                    v.X = (v.X + dx * invDist * dt) * v.W;
                    v.Y = (v.Y + dy * invDist * dt) * v.W;
                    v.Z = (v.Z + dz * invDist * dt) * v.W;
                    p.X += v.X * dt;
                    p.Y += v.Y * dt;
                    p.Z += v.Z * dt;
                }
            }
        }
    }

    private static App CreateParallelBenchApp(int entityCount, ExecutorMode mode, int workers, CancellationToken ct)
    {
        var partitions = Math.Max(4, workers * 4);
        var integrateSys = SystemDefinition.Define(
            "bench.parallel.integrate",
            on: CoreSchedules.Update,
            paramsMap: new()
            {
                ["bodies"] = SystemParam.ParallelQuery(
                    [QueryTerm.Write(PosDef), QueryTerm.Write(VelDef), QueryTerm.Read(AccDef)],
                    slicePartitions: partitions),
            },
            run: ctx =>
            {
                var q = ctx.Query("bodies");
                var slices = ctx.CurrentSlice is { } only ? [only] : q.Slices(partitions);
                IntegrateParallelSlices(slices);
            },
            runSlices: static (_, slices) => IntegrateParallelSlices(slices));

        var plugin = new PluginDefinition(
            "bench.parallel",
            register: [PosDef, VelDef, AccDef, integrateSys]);

        var host = new MultithreadedHost(coreBudget: Math.Max(workers, Environment.ProcessorCount));
        var app = App.Create(new AppOptions(
            Plugins: [plugin],
            Host: host,
            ExecutorMode: mode,
            Workers: workers,
            Profile: false));
        try
        {
            app.StartAsync(ct).GetAwaiter().GetResult();
            var inits = new[] { PosDef.Init(), VelDef.Init(), AccDef.Init() };
            for (var i = 0; i < entityCount; i++)
            {
                var e = app.World.Spawn(inits);
                var f = (i & 255) * 0.05f;
                app.World.Set(e, PosDef, new Vec4Pod(f, -f * 0.5f, f * 0.25f, 1f));
                app.World.Set(e, VelDef, new Vec4Pod(0.2f, 0.1f, -0.15f, 0.998f));
                app.World.Set(e, AccDef, new Vec4Pod(1f, 2f, -1f, 0f));
            }
            return app;
        }
        catch
        {
            DisposeAppSync(app);
            throw;
        }
    }

    private static BenchCaseResult RunParallelExecutor(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        int? threads,
        CancellationToken ct)
    {
        var (count, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (4_000, 1, 5),
            BenchTier.Heavy => (200_000, 2, 8),
            _ => (1_000_000, 2, 8),
        };

        var workers = Math.Max(1, threads ?? Math.Max(2, Environment.ProcessorCount));
        var wCount = warmup ?? defWarmup;
        var iCount = Math.Max(1, iterations ?? defIters);

        double singleMeanMs;
        var singleApp = CreateParallelBenchApp(count, ExecutorMode.Single, workers: 1, ct);
        try
        {
            for (var w = 0; w < wCount; w++)
            {
                ct.ThrowIfCancellationRequested();
                singleApp.Step(1.0 / 60.0);
            }
            double totalSingle = 0.0;
            for (var i = 0; i < iCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var t0 = Stopwatch.GetTimestamp();
                singleApp.Step(1.0 / 60.0);
                totalSingle += (Stopwatch.GetTimestamp() - t0) * CoreTicksToMs;
            }
            singleMeanMs = totalSingle / iCount;
        }
        finally
        {
            DisposeAppSync(singleApp);
        }

        var parallelApp = CreateParallelBenchApp(count, ExecutorMode.Parallel, workers, ct);
        try
        {
            var res = BenchMeasure.RunLoop(
                spec,
                tier,
                defWarmup,
                defIters,
                warmup,
                iterations,
                itemsPerSample: count,
                step: _ => parallelApp.Step(1.0 / 60.0),
                ct: ct);

            var multiMs = res.Stats.MeanMs;
            var speedup = multiMs > 0.0 ? singleMeanMs / multiMs : 0.0;
            return res with
            {
                Counters = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["entities"] = count,
                    ["workers"] = workers,
                    ["singleMs"] = singleMeanMs,
                    ["multiMs"] = multiMs,
                    ["speedup"] = speedup,
                },
            };
        }
        finally
        {
            DisposeAppSync(parallelApp);
        }
    }

    private static BenchCaseResult RunCommandsStorm(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (totalCommands, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (1_000, 1, 5),
            BenchTier.Heavy => (50_000, 1, 5),
            _ => (250_000, 1, 4),
        };

        const int opsPerEntity = 5;
        var batches = totalCommands / opsPerEntity;
        var actualCommands = batches * opsPerEntity;
        var spawnInits = new[] { PosDef.Init() };
        var stepCounter = 0;

        var stormSys = SystemDefinition.Define(
            "bench.commands.storm",
            on: CoreSchedules.Update,
            paramsMap: new() { ["cmd"] = SystemParam.Commands() },
            run: ctx =>
            {
                var cmd = ctx.Commands;
                var baseVal = (stepCounter++ & 63) * 0.25f;
                for (var i = 0; i < batches; i++)
                {
                    var e = cmd.Spawn(spawnInits);
                    var pos = new Vec4Pod(baseVal + i, -i * 0.5f, baseVal, 1f);
                    cmd.Set(e, PosDef, in pos);
                    cmd.Insert(e, TagDefs[0]);
                    cmd.Remove(e, TagDefs[0]);
                    cmd.Despawn(e);
                }
            });

        var plugin = new PluginDefinition(
            "bench.commands",
            register: [PosDef, TagDefs[0], stormSys]);

        var app = App.Create(new AppOptions(
            Plugins: [plugin],
            ExecutorMode: ExecutorMode.Single,
            Profile: false));
        try
        {
            app.StartAsync(ct).GetAwaiter().GetResult();
            return BenchMeasure.RunLoop(
                spec,
                tier,
                defWarmup,
                defIters,
                warmup,
                iterations,
                itemsPerSample: actualCommands,
                step: _ => app.Step(1.0 / 60.0),
                counters: new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["commands"] = actualCommands,
                    ["cycles"] = batches,
                },
                ct: ct);
        }
        finally
        {
            DisposeAppSync(app);
        }
    }

    private static BenchCaseResult RunHierarchyTransform(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        int? threads,
        CancellationToken ct)
    {
        var (nodeCount, rootCount, branching, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (1_024, 8, 3, 2, 8),
            BenchTier.Heavy => (50_000, 32, 3, 2, 8),
            _ => (250_000, 64, 3, 2, 6),
        };

        var workers = Math.Max(1, threads ?? Math.Max(1, Environment.ProcessorCount));
        var host = new MultithreadedHost(coreBudget: Math.Max(workers, Environment.ProcessorCount));
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance],
            Host: host,
            ExecutorMode: WorkerThreads.ModeFor(workers) ?? ExecutorMode.Single,
            Workers: workers,
            Profile: false));
        try
        {
            app.StartAsync(ct).GetAwaiter().GetResult();
            var world = app.World;

            var roots = new List<Entity>(rootCount);
            var midNodes = new List<Entity>(rootCount * branching);
            var queue = new Queue<(Entity Entity, int Depth)>(nodeCount);
            var spawned = 0;
            var maxDepth = 0;

            var rootInits = new[] { CoreComponents.Transform.Init() };
            for (var r = 0; r < rootCount && spawned < nodeCount; r++)
            {
                var e = world.Spawn(rootInits);
                world.Set(e, CoreComponents.Transform, new TransformData(
                    new Vector3(r * 2f, 0f, 0f),
                    new Vector4(0f, 0f, 0f, 1f),
                    Vector3.One));
                roots.Add(e);
                queue.Enqueue((e, 0));
                spawned++;
            }

            while (spawned < nodeCount && queue.Count > 0)
            {
                var (parent, depth) = queue.Dequeue();
                var childDepth = depth + 1;
                if (childDepth > maxDepth) maxDepth = childDepth;
                var childInits = new[]
                {
                    CoreComponents.Transform.Init(),
                    CoreComponents.ChildOf.Init(("parent", parent)),
                };
                for (var b = 0; b < branching && spawned < nodeCount; b++)
                {
                    var c = world.Spawn(childInits);
                    world.Set(c, CoreComponents.Transform, new TransformData(
                        new Vector3(0.5f * (b - 1.5f), 0.75f, 0.25f * childDepth),
                        new Vector4(0f, 0f, 0f, 1f),
                        Vector3.One));
                    if (childDepth == 2 && (b & 1) == 0)
                        midNodes.Add(c);
                    queue.Enqueue((c, childDepth));
                    spawned++;
                }
            }

            // Prime initial global matrices before timed mutations.
            app.Step(1.0 / 60.0);

            var rootArr = roots.ToArray();
            var midArr = midNodes.ToArray();
            var tick = 1;

            return BenchMeasure.RunLoop(
                spec,
                tier,
                defWarmup,
                defIters,
                warmup,
                iterations,
                itemsPerSample: spawned,
                step: _ =>
                {
                    var angle = (tick++ & 1023) * 0.01f;
                    var half = angle * 0.5f;
                    var sin = MathF.Sin(half);
                    var cos = MathF.Cos(half);
                    var rot = new Vector4(0f, sin, 0f, cos);
                    for (var i = 0; i < rootArr.Length; i++)
                    {
                        world.Set(rootArr[i], CoreComponents.Transform, new TransformData(
                            new Vector3(i * 2f + sin, cos * 0.25f, 0f),
                            rot,
                            Vector3.One));
                    }
                    var midRot = new Vector4(sin, 0f, 0f, cos);
                    for (var i = 0; i < midArr.Length; i++)
                    {
                        world.Set(midArr[i], CoreComponents.Transform, new TransformData(
                            new Vector3(0.5f, 0.75f + sin * 0.1f, 0.5f),
                            midRot,
                            Vector3.One));
                    }
                    app.Step(1.0 / 60.0);
                },
                counters: new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["nodes"] = spawned,
                    ["roots"] = rootArr.Length,
                    ["midMutated"] = midArr.Length,
                    ["maxDepth"] = maxDepth,
                    ["workers"] = workers,
                },
                ct: ct);
        }
        finally
        {
            DisposeAppSync(app);
        }
    }

    private static BenchCaseResult RunMessageBus(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (count, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (2_000, 1, 5),
            BenchTier.Heavy => (200_000, 1, 4),
            _ => (1_000_000, 1, 2),
        };

        using var store = new MessageStore([BenchMsgDef]);
        long cursor = 0;
        double writeMs = 0.0;
        double readMs = 0.0;
        double endStepMs = 0.0;
        long readTotal = 0;

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: count,
            step: iter =>
            {
                var t0 = Stopwatch.GetTimestamp();
                var baseSeq = unchecked((uint)((long)Math.Max(0, iter) * count));
                for (var i = 0; i < count; i++)
                {
                    var msg = new BenchMessagePod(baseSeq + (uint)i, i * 0.5f, -i * 0.25f, (uint)(i & 15));
                    store.Write(BenchMsgDef, in msg);
                }
                var t1 = Stopwatch.GetTimestamp();

                var (first, end) = store.Live(BenchMsgDef);
                var from = Math.Max(cursor, first);
                long seen = 0;
                foreach (var rec in store.Read(BenchMsgDef, from, end))
                {
                    if (rec.Flags < 16u) seen++;
                }
                cursor = end;
                var t2 = Stopwatch.GetTimestamp();

                store.EndStep();
                var t3 = Stopwatch.GetTimestamp();

                if (iter >= 0)
                {
                    writeMs += (t1 - t0) * CoreTicksToMs;
                    readMs += (t2 - t1) * CoreTicksToMs;
                    endStepMs += (t3 - t2) * CoreTicksToMs;
                    readTotal = seen;
                }
            },
            ct: ct);

        var n = Math.Max(1, res.Stats.Count);
        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["messages"] = count,
                ["readCount"] = readTotal,
                ["writeMs"] = writeMs / n,
                ["readMs"] = readMs / n,
                ["endStepMs"] = endStepMs / n,
            },
        };
    }

    private static BenchCaseResult RunWorldHash(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (count, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (256, 1, 4),
            BenchTier.Heavy => (8_192, 1, 3),
            _ => (32_768, 1, 2),
        };

        using var world = CreateBenchWorld();
        const int groupSize = 4;
        var rootCount = Math.Max(1, count / 16);
        var roots = new Entity[rootCount];
        var spawned = 0;

        var rootInits = new[] { PosDef.Init(), VelDef.Init() };
        for (var r = 0; r < rootCount && spawned < count; r++)
        {
            var e = world.Spawn(rootInits);
            // Repeat identical component values across root pairs to exercise symmetric refinement.
            var bucket = (r >> 1) * 1.5f;
            world.Set(e, PosDef, new Vec4Pod(bucket, 0f, -bucket, 1f));
            world.Set(e, VelDef, new Vec4Pod(0.5f, 0f, 0.5f, 1f));
            roots[r] = e;
            spawned++;
        }

        var parentIdx = 0;
        var peerBuf = new Entity[groupSize];
        while (spawned < count)
        {
            var parent = roots[parentIdx % rootCount];
            parentIdx++;
            var childInits = new[]
            {
                PosDef.Init(),
                VelDef.Init(),
                PeerLinkDef.Init(),
                CoreComponents.ChildOf.Init(("parent", parent)),
            };
            var batch = Math.Min(groupSize, count - spawned);
            var symVal = (parentIdx & 7) * 0.5f;
            for (var b = 0; b < batch; b++)
            {
                var c = world.Spawn(childInits);
                world.Set(c, PosDef, new Vec4Pod(symVal, 1f, symVal, 1f));
                world.Set(c, VelDef, new Vec4Pod(0.25f, -0.25f, 0f, 1f));
                peerBuf[b] = c;
                spawned++;
            }
            for (var b = 0; b + 1 < batch; b += 2)
            {
                world.Insert(peerBuf[b], PeerLinkDef.Init(("target", peerBuf[b + 1])));
                world.Insert(peerBuf[b + 1], PeerLinkDef.Init(("target", peerBuf[b])));
            }
        }

        var hashLen = 0;
        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: spawned,
            step: _ =>
            {
                var digest = WorldHasher.Compute(world);
                hashLen = digest.Hash.Length;
            },
            ct: ct);

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["entities"] = spawned,
                ["roots"] = rootCount,
                ["hashChars"] = hashLen,
            },
        };
    }

    private static BenchCaseResult RunSceneOverridesScan(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (count, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (100, 1, 4),
            BenchTier.Heavy => (1_000, 1, 3),
            _ => (10_000, 1, 2),
        };

        var app = App.Create(new AppOptions(Plugins: [BenchOverridesPlugin], ExecutorMode: ExecutorMode.Single, Profile: false));
        try
        {
            app.StartAsync(ct).GetAwaiter().GetResult();
            const string paintRef = "bench.material:Assets/Paint.material";
            var paint = app.Assets.Load(paintRef);
            app.Assets.SettledAsync(ct).GetAwaiter().GetResult();
            app.Step(1.0 / 60.0);

            for (var i = 0; i < count; i++)
            {
                var paintObj = new JsonObject { ["mat"] = paintRef };
                app.World.Spawn(
                    CoreComponents.SceneId.Init($"inst{i}"),
                    SceneComponents.SceneOverrides.Init(new SceneOverrideSet(
                        versions: new Dictionary<string, int> { [PaintDef.Id] = 1 },
                        entities: new Dictionary<string, SceneEntityOverride>
                        {
                            [$"member{i}"] = new(set: new Dictionary<string, JsonNode?> { [PaintDef.Id] = paintObj }),
                        },
                        addedEntities: [new SceneAddedEntity($"extra{i}", components: new JsonObject { [PaintDef.Id] = paintObj.DeepClone() })])));
            }

            var referrers = 0;
            var res = BenchMeasure.RunLoop(
                spec,
                tier,
                defWarmup,
                defIters,
                warmup,
                iterations,
                itemsPerSample: count,
                step: _ =>
                {
                    WorldHasher.Compute(app.World);
                    referrers = AssetReferrers.GetReferences(app.World).TryGetValue(paint, out var list) ? list.Count : 0;
                },
                ct: ct);

            return res with
            {
                Counters = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["entities"] = count,
                    ["referrers"] = referrers,
                },
            };
        }
        finally
        {
            DisposeAppSync(app);
        }
    }

    private static BenchCaseResult RunChangeFeedRpc(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (mutations, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (256, 1, 5),
            BenchTier.Heavy => (5_000, 1, 4),
            _ => (19_000, 1, 3),
        };

        var perOp = Math.Min(mutations, ChangeFeed.Capacity - 100) / 4;
        var structuralPerStep = perOp * 4;

        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, BenchComponentsPlugin],
            ExecutorMode: ExecutorMode.Single,
            Profile: false));
        try
        {
            app.StartAsync(ct).GetAwaiter().GetResult();
            var world = app.World;

            // Keep a fixed set of persistent entities so world.query and chunk-level changed ticks stay populated.
            var persistent = new Entity[64];
            var baseInits = new[] { PosDef.Init() };
            for (var i = 0; i < persistent.Length; i++)
            {
                persistent[i] = world.Spawn(baseInits);
                world.Set(persistent[i], PosDef, new Vec4Pod(i, 0f, 0f, 1f));
            }

            _ = ChangeFeed.For(world);
            var client = new ProtocolClient(app.Inspection!.CreateHandler());
            var initRes = client.CallAsync("world.changes", null, ct).GetAwaiter().GetResult()?.AsObject()
                ?? throw new InvalidOperationException("world.changes did not return a JSON object.");
            var cursor = initRes["cursor"]?.GetValue<string>()
                ?? throw new InvalidOperationException("world.changes did not return an initial cursor.");

            var queryParams = new JsonObject
            {
                ["with"] = new JsonArray(PosDef.Id),
                ["limit"] = 100,
            };
            var scratch = new Entity[perOp];
            var lastStructural = 0;
            var lastChanged = 0;
            var lastQueried = 0;
            var stepSeq = 0;

            var res = BenchMeasure.RunLoop(
                spec,
                tier,
                defWarmup,
                defIters,
                warmup,
                iterations,
                itemsPerSample: structuralPerStep + persistent.Length,
                step: _ =>
                {
                    var s = ++stepSeq;
                    world.Tick++;
                    for (var i = 0; i < persistent.Length; i++)
                        world.Set(persistent[i], PosDef, new Vec4Pod(i, s * 0.1f, 0f, 1f));

                    for (var i = 0; i < perOp; i++)
                        scratch[i] = world.Spawn(baseInits);
                    for (var i = 0; i < perOp; i++)
                        world.Insert(scratch[i], TagDefs[0]);
                    for (var i = 0; i < perOp; i++)
                        world.Remove(scratch[i], TagDefs[0]);
                    for (var i = 0; i < perOp; i++)
                        world.Despawn(scratch[i]);

                    var changesObj = client.CallAsync(
                        "world.changes",
                        new JsonObject { ["since"] = cursor },
                        ct).GetAwaiter().GetResult()!.AsObject();
                    cursor = changesObj["cursor"]!.GetValue<string>();
                    lastStructural = (changesObj["structural"] as JsonArray)?.Count ?? 0;
                    lastChanged = (changesObj["changed"] as JsonArray)?.Count ?? 0;

                    var queryObj = client.CallAsync("world.query", queryParams, ct).GetAwaiter().GetResult()!.AsObject();
                    lastQueried = (queryObj["entities"] as JsonArray)?.Count ?? 0;
                },
                ct: ct);

            return res with
            {
                Counters = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["structural"] = lastStructural,
                    ["changed"] = lastChanged,
                    ["queried"] = lastQueried,
                    ["feedCapacity"] = ChangeFeed.Capacity,
                },
            };
        }
        finally
        {
            DisposeAppSync(app);
        }
    }
}
