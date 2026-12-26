using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Native;
using Icicle.Importers;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render.Extract;
using Icicle.Render.Gi;
using Icicle.Render.Pools;
using Icicle.Text;
using Icicle.Text.Fonts;
using Icicle.UI;
using ImporterPng = Icicle.Importers.PngCodec;

namespace Icicle.Cli.Bench;

public static partial class MicroBenchmarkRegistry
{
    private static readonly double SubTicksToMs = 1000.0 / Stopwatch.Frequency;
    private static readonly Lock s_fontLock = new();
    private static bool s_fontsRegistered;

    private static void EnsureBundledFonts()
    {
        if (Volatile.Read(ref s_fontsRegistered))
            return;
        lock (s_fontLock)
        {
            if (s_fontsRegistered)
                return;
            BuiltInFonts.Register();
            Volatile.Write(ref s_fontsRegistered, true);
        }
    }

    static partial void AddSubsystemBenchmarks(List<MicroBenchmarkSpec> list)
    {
        MicroBenchmarkSpec joltPile3d = null!;
        joltPile3d = new MicroBenchmarkSpec(
            Id: "physics.jolt-pile-3d",
            Category: "physics",
            Description: "Stacked 3D dynamic Rigid Body grid dropped under Jolt simulation",
            Unit: "body-steps/s",
            SmokeScale: "125 bodies",
            HeavyScale: "4,000 bodies",
            ExtremeScale: "12,000 bodies",
            Run: (tier, warmup, iterations, threads, ct) => RunJoltPile3d(joltPile3d, tier, warmup, iterations, threads, ct));
        list.Add(joltPile3d);

        MicroBenchmarkSpec joltPile2d = null!;
        joltPile2d = new MicroBenchmarkSpec(
            Id: "physics.jolt-pile-2d",
            Category: "physics",
            Description: "Stacked 2D planar dynamic Rigid Bodies simulated on Jolt",
            Unit: "body-steps/s",
            SmokeScale: "100 bodies",
            HeavyScale: "2,500 bodies",
            ExtremeScale: "8,000 bodies",
            Run: (tier, warmup, iterations, threads, ct) => RunJoltPile2d(joltPile2d, tier, warmup, iterations, threads, ct));
        list.Add(joltPile2d);

        MicroBenchmarkSpec joltQueries = null!;
        joltQueries = new MicroBenchmarkSpec(
            Id: "physics.jolt-queries",
            Category: "physics",
            Description: "Mixed Raycast, OverlapShape, and ShapeCast narrow-phase query storm",
            Unit: "queries/s",
            SmokeScale: "200 bodies / 256 queries",
            HeavyScale: "4,000 bodies / 8,192 queries",
            ExtremeScale: "12,000 bodies / 50,000 queries",
            Run: (tier, warmup, iterations, _, ct) => RunJoltQueries(joltQueries, tier, warmup, iterations, ct));
        list.Add(joltQueries);

        MicroBenchmarkSpec joltScaling = null!;
        joltScaling = new MicroBenchmarkSpec(
            Id: "physics.jolt-scaling",
            Category: "physics",
            Description: "Active 3D Jolt simulation throughput: multi-threaded WorkerThreads vs single-threaded",
            Unit: "body-steps/s",
            SmokeScale: "250 active bodies",
            HeavyScale: "4,000 active bodies",
            ExtremeScale: "10,000 active bodies",
            Run: (tier, warmup, iterations, threads, ct) => RunJoltScaling(joltScaling, tier, warmup, iterations, threads, ct));
        list.Add(joltScaling);

        MicroBenchmarkSpec clusterDag = null!;
        clusterDag = new MicroBenchmarkSpec(
            Id: "importer.cluster-dag",
            Category: "importer",
            Description: "ClusterDagBuilder.Build with streaming page partitioning on a displaced procedural grid",
            Unit: "tris/s",
            SmokeScale: "2,048 tris",
            HeavyScale: "65,536 tris",
            ExtremeScale: "262,144 tris",
            Run: (tier, warmup, iterations, _, ct) => RunClusterDag(clusterDag, tier, warmup, iterations, ct));
        list.Add(clusterDag);

        MicroBenchmarkSpec meshSdf = null!;
        meshSdf = new MicroBenchmarkSpec(
            Id: "importer.mesh-sdf",
            Category: "importer",
            Description: "MeshSdfBaker.Bake double-precision BVH signed distance field on a watertight UV sphere",
            Unit: "voxels/s",
            SmokeScale: "512 tris @ 16^3",
            HeavyScale: "8,192 tris @ 48^3",
            ExtremeScale: "32,768 tris @ 64^3",
            Run: (tier, warmup, iterations, _, ct) => RunMeshSdf(meshSdf, tier, warmup, iterations, ct));
        list.Add(meshSdf);

        MicroBenchmarkSpec tangents = null!;
        tangents = new MicroBenchmarkSpec(
            Id: "importer.tangents",
            Category: "importer",
            Description: "TangentGenerator.GenerateCornerTangents MikkTSpace corner tangent generation",
            Unit: "tris/s",
            SmokeScale: "2,048 tris",
            HeavyScale: "65,536 tris",
            ExtremeScale: "262,144 tris",
            Run: (tier, warmup, iterations, _, ct) => RunTangents(tangents, tier, warmup, iterations, ct));
        list.Add(tangents);

        MicroBenchmarkSpec imageMipmap = null!;
        imageMipmap = new MicroBenchmarkSpec(
            Id: "importer.image-mipmap",
            Category: "importer",
            Description: "PngCodec.EncodeRgba8 + Decode + MipmapGenerator.GeneratePackedMipChain pipeline",
            Unit: "pixels/s",
            SmokeScale: "128x128 RGBA8",
            HeavyScale: "1024x1024 RGBA8",
            ExtremeScale: "2048x2048 RGBA8",
            Run: (tier, warmup, iterations, _, ct) => RunImageMipmap(imageMipmap, tier, warmup, iterations, ct));
        list.Add(imageMipmap);

        MicroBenchmarkSpec gltfParse = null!;
        gltfParse = new MicroBenchmarkSpec(
            Id: "importer.gltf-parse",
            Category: "importer",
            Description: "GltfDocument.Parse and full accessor decode on an in-memory multi-primitive GLB",
            Unit: "tris/s",
            SmokeScale: "1,024 tris",
            HeavyScale: "32,768 tris",
            ExtremeScale: "131,072 tris",
            Run: (tier, warmup, iterations, _, ct) => RunGltfParse(gltfParse, tier, warmup, iterations, ct));
        list.Add(gltfParse);

        MicroBenchmarkSpec lightmapBake = null!;
        lightmapBake = new MicroBenchmarkSpec(
            Id: "importer.lightmap-bake",
            Category: "importer",
            Description: "LightmapBaker.Bake CPU raytraced multi-bounce lightmap and probe grid",
            Unit: "texels/s",
            SmokeScale: "4 inst 64^2 4 spp 1 bounce",
            HeavyScale: "24 inst 256^2 16 spp 2 bounces",
            ExtremeScale: "64 inst 512^2 64 spp 3 bounces",
            Run: (tier, warmup, iterations, _, ct) => RunLightmapBake(lightmapBake, tier, warmup, iterations, ct));
        list.Add(lightmapBake);

        MicroBenchmarkSpec uiLayoutPaint = null!;
        uiLayoutPaint = new MicroBenchmarkSpec(
            Id: "ui.layout-paint",
            Category: "ui",
            Description: "UiTree Flexbox Build, Layout, and Paint full rebuild vs Memo BuildBoundary hit",
            Unit: "nodes/s",
            SmokeScale: "200 nodes",
            HeavyScale: "4,000 nodes",
            ExtremeScale: "20,000 nodes",
            Run: (tier, warmup, iterations, _, ct) => RunUiLayoutPaint(uiLayoutPaint, tier, warmup, iterations, ct));
        list.Add(uiLayoutPaint);

        MicroBenchmarkSpec textShapeRaster = null!;
        textShapeRaster = new MicroBenchmarkSpec(
            Id: "text.shape-raster",
            Category: "text",
            Description: "TextEngine mixed Latin+CJK shaping (Inter/Noto Sans SC/JetBrains Mono) and glyph rasterization",
            Unit: "runs/s",
            SmokeScale: "64 runs",
            HeavyScale: "2,000 runs",
            ExtremeScale: "10,000 distinct runs (>4096 LRU)",
            Run: (tier, warmup, iterations, _, ct) => RunTextShapeRaster(textShapeRaster, tier, warmup, iterations, ct));
        list.Add(textShapeRaster);
    }

    // -------------------------------------------------------------------------
    // Physics (Jolt)
    // -------------------------------------------------------------------------

    private static PhysicsWorldOptions HighCapacityJoltOptions(int bodyCount, int workerThreads) =>
        new(
            MaxBodies: Math.Max(16_384, bodyCount + 128),
            MaxBodyPairs: 262_144,
            MaxContactConstraints: 65_536,
            WorkerThreads: workerThreads);

    private static void Populate3dPile(IPhysicsWorld world, int count, RigidBodyFlags flags)
    {
        world.SetGravity(new Vector3(0f, -9.81f, 0f));
        var floor = new RigidBodyDesc(
            Kind: RigidBodyKind.Static,
            IsPlanar: false,
            Position: new Vector3(0f, -1f, 0f),
            Rotation: Quaternion.Identity,
            LinearVelocity: Vector3.Zero,
            AngularVelocity: Vector3.Zero,
            Mass: 0f,
            Flags: RigidBodyFlags.None,
            Dynamic: BodyDynamicProperties.Default,
            Surface: SurfaceMaterial.Default,
            Shape3D: QueryShape.Box(200f, 1f, 200f));
        world.CreateBody(Entity.FromParts(1u, 1u), in floor);

        var side = Math.Max(2, (int)Math.Ceiling(Math.Cbrt(count)));
        var layerSize = side * side;
        var half = (side - 1) * 0.5f;
        var boxShape = QueryShape.Box(0.45f, 0.45f, 0.45f);
        var surface = SurfaceMaterial.Default with { Friction = 0.5f, Restitution = 0.05f };

        for (var i = 0; i < count; i++)
        {
            var yLayer = i / layerSize;
            var rem = i - yLayer * layerSize;
            var xIdx = rem % side;
            var zIdx = rem / side;
            var jitterX = ((i * 37) % 11 - 5) * 0.008f;
            var jitterZ = ((i * 53) % 11 - 5) * 0.008f;
            var desc = new RigidBodyDesc(
                Kind: RigidBodyKind.Dynamic,
                IsPlanar: false,
                Position: new Vector3((xIdx - half) * 1.04f + jitterX, 0.55f + yLayer * 1.02f, (zIdx - half) * 1.04f + jitterZ),
                Rotation: Quaternion.Identity,
                LinearVelocity: Vector3.Zero,
                AngularVelocity: Vector3.Zero,
                Mass: 1f,
                Flags: flags,
                Dynamic: BodyDynamicProperties.Default,
                Surface: surface,
                Shape3D: boxShape);
            world.CreateBody(Entity.FromParts((uint)(i + 2), 1u), in desc);
        }
    }

    private static BenchCaseResult RunJoltPile3d(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        int? threads,
        CancellationToken ct)
    {
        var (count, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (125, 2, 8),
            BenchTier.Heavy => (4_000, 4, 12),
            _ => (12_000, 4, 10),
        };

        var workers = Math.Max(0, threads ?? Math.Max(0, Environment.ProcessorCount - 1));
        using var world = JoltPhysicsBackend.Shared.CreateWorld(HighCapacityJoltOptions(count, workers));
        Populate3dPile(world, count, RigidBodyFlags.CanSleep);

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: count,
            step: _ => world.Step(1f / 60f),
            ct: ct);

        var stats = world.GetStats();
        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["bodies"] = count,
                ["activeBodies"] = stats.ActiveBodies,
                ["workers"] = world.WorkerThreads,
            },
        };
    }

    private static BenchCaseResult RunJoltPile2d(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        int? threads,
        CancellationToken ct)
    {
        var (count, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (100, 2, 8),
            BenchTier.Heavy => (2_500, 4, 12),
            _ => (8_000, 4, 10),
        };

        var workers = Math.Max(0, threads ?? Math.Max(0, Environment.ProcessorCount - 1));
        using var world = JoltPhysicsBackend.Shared.CreateWorld(HighCapacityJoltOptions(count, workers));
        world.SetGravity(new Vector3(0f, -9.81f, 0f));

        var cols = Math.Max(4, (int)Math.Ceiling(Math.Sqrt(count * 1.5)));
        var halfSpan = cols * 0.56f;
        var wallSurface = SurfaceMaterial.Default with { Friction = 0.4f };

        void AddStatic2d(uint id, float x, float y, float hx, float hy)
        {
            var desc = new RigidBodyDesc(
                Kind: RigidBodyKind.Static,
                IsPlanar: true,
                Position: new Vector3(x, y, 0f),
                Rotation: Quaternion.Identity,
                LinearVelocity: Vector3.Zero,
                AngularVelocity: Vector3.Zero,
                Mass: 0f,
                Flags: RigidBodyFlags.None,
                Dynamic: BodyDynamicProperties.Default,
                Surface: wallSurface,
                Shape3D: default,
                Shape2D: QueryShape2D.Box(hx, hy));
            world.CreateBody(Entity.FromParts(id, 1u), in desc);
        }

        AddStatic2d(1u, 0f, -1f, halfSpan + 4f, 1f);
        AddStatic2d(2u, -(halfSpan + 2f), 80f, 1f, 100f);
        AddStatic2d(3u, halfSpan + 2f, 80f, 1f, 100f);

        var box2d = QueryShape2D.Box(0.45f, 0.45f);
        var circle2d = QueryShape2D.Circle(0.45f);
        var halfCols = (cols - 1) * 0.5f;

        for (var i = 0; i < count; i++)
        {
            var row = i / cols;
            var col = i - row * cols;
            var jitterX = ((i * 29) % 9 - 4) * 0.01f;
            var desc = new RigidBodyDesc(
                Kind: RigidBodyKind.Dynamic,
                IsPlanar: true,
                Position: new Vector3((col - halfCols) * 1.05f + jitterX, 0.55f + row * 1.02f, 0f),
                Rotation: Quaternion.Identity,
                LinearVelocity: Vector3.Zero,
                AngularVelocity: Vector3.Zero,
                Mass: 1f,
                Flags: RigidBodyFlags.CanSleep,
                Dynamic: BodyDynamicProperties.Default,
                Surface: wallSurface,
                Shape3D: default,
                Shape2D: (i & 1) == 0 ? box2d : circle2d);
            world.CreateBody(Entity.FromParts((uint)(i + 4), 1u), in desc);
        }

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: count,
            step: _ => world.Step(1f / 60f),
            ct: ct);

        var stats = world.GetStats();
        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["bodies"] = count,
                ["activeBodies"] = stats.ActiveBodies,
                ["workers"] = world.WorkerThreads,
            },
        };
    }

    private static BenchCaseResult RunJoltQueries(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (bodyCount, queryCount, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (200, 256, 1, 5),
            BenchTier.Heavy => (4_000, 8_192, 1, 5),
            _ => (12_000, 50_000, 1, 3),
        };

        using var world = JoltPhysicsBackend.Shared.CreateWorld(HighCapacityJoltOptions(bodyCount, workerThreads: 0));
        var side = Math.Max(2, (int)Math.Ceiling(Math.Cbrt(bodyCount)));
        var layer = side * side;
        var half = (side - 1) * 0.5f;
        var spacing = 2.0f;
        var span = side * spacing;
        var boxShape = QueryShape.Box(0.55f, 0.55f, 0.55f);
        var sphereShape = QueryShape.Sphere(0.55f);

        for (var i = 0; i < bodyCount; i++)
        {
            var y = i / layer;
            var rem = i - y * layer;
            var x = rem % side;
            var z = rem / side;
            var desc = new RigidBodyDesc(
                Kind: RigidBodyKind.Static,
                IsPlanar: false,
                Position: new Vector3((x - half) * spacing, y * spacing, (z - half) * spacing),
                Rotation: Quaternion.Identity,
                LinearVelocity: Vector3.Zero,
                AngularVelocity: Vector3.Zero,
                Mass: 0f,
                Flags: RigidBodyFlags.None,
                Dynamic: BodyDynamicProperties.Default,
                Surface: SurfaceMaterial.Default,
                Shape3D: (i & 1) == 0 ? boxShape : sphereShape);
            world.CreateBody(Entity.FromParts((uint)(i + 1), 1u), in desc);
        }

        // Flush broadphase tree once before timing queries.
        world.Step(1f / 60f);

        var origins = new Vector3[queryCount];
        var dirs = new Vector3[queryCount];
        uint state = 0x9E37_79B9u;
        float NextSigned()
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (state & 0xFFFFu) / 32767.5f - 1f;
        }

        for (var i = 0; i < queryCount; i++)
        {
            origins[i] = new Vector3(NextSigned() * span * 0.6f, (NextSigned() * 0.5f + 0.5f) * span, NextSigned() * span * 0.6f);
            var d = new Vector3(NextSigned(), NextSigned(), NextSigned());
            dirs[i] = d.LengthSquared() > 1e-4f ? Vector3.Normalize(d) : Vector3.UnitX;
        }

        var overlapSphere = QueryShape.Sphere(1.4f);
        var castSphere = QueryShape.Sphere(0.35f);
        var overlapScratch = new List<Entity>(32);
        var maxDist = MathF.Max(12f, span * 0.75f);
        long lastHits = 0;

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: queryCount,
            step: _ =>
            {
                long hits = 0;
                for (var i = 0; i < queryCount; i++)
                {
                    switch (i % 3)
                    {
                        case 0:
                            if (world.Raycast(origins[i], dirs[i], maxDist).HasValue) hits++;
                            break;
                        case 1:
                            var pose = QueryPose.At(origins[i]);
                            hits += world.OverlapShape(in overlapSphere, in pose, overlapScratch);
                            break;
                        default:
                            var castPose = QueryPose.At(origins[i]);
                            if (world.ShapeCast(in castSphere, in castPose, dirs[i], maxDist).HasValue) hits++;
                            break;
                    }
                }
                lastHits = hits;
            },
            ct: ct);

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["bodies"] = bodyCount,
                ["queries"] = queryCount,
                ["hits"] = lastHits,
            },
        };
    }

    private static BenchCaseResult RunJoltScaling(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        int? threads,
        CancellationToken ct)
    {
        var (count, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (250, 2, 5),
            BenchTier.Heavy => (4_000, 4, 8),
            _ => (10_000, 4, 6),
        };

        var workers = Math.Max(1, threads ?? Math.Max(2, Environment.ProcessorCount - 1));
        var wCount = warmup ?? defWarmup;
        var iCount = Math.Max(1, iterations ?? defIters);

        double singleMeanMs;
        using (var singleWorld = JoltPhysicsBackend.Shared.CreateWorld(HighCapacityJoltOptions(count, workerThreads: 0)))
        {
            Populate3dPile(singleWorld, count, RigidBodyFlags.None);
            for (var w = 0; w < wCount; w++)
            {
                ct.ThrowIfCancellationRequested();
                singleWorld.Step(1f / 60f);
            }
            double totalSingle = 0.0;
            for (var i = 0; i < iCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var t0 = Stopwatch.GetTimestamp();
                singleWorld.Step(1f / 60f);
                totalSingle += (Stopwatch.GetTimestamp() - t0) * SubTicksToMs;
            }
            singleMeanMs = totalSingle / iCount;
        }

        using var multiWorld = JoltPhysicsBackend.Shared.CreateWorld(HighCapacityJoltOptions(count, workerThreads: workers));
        Populate3dPile(multiWorld, count, RigidBodyFlags.None);

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: count,
            step: _ => multiWorld.Step(1f / 60f),
            ct: ct);

        var multiMs = res.Stats.MeanMs;
        var speedup = multiMs > 0.0 ? singleMeanMs / multiMs : 0.0;
        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["bodies"] = count,
                ["workers"] = multiWorld.WorkerThreads,
                ["singleMs"] = singleMeanMs,
                ["multiMs"] = multiMs,
                ["speedup"] = speedup,
            },
        };
    }

    // -------------------------------------------------------------------------
    // Procedural Mesh Builders & Importers
    // -------------------------------------------------------------------------

    private static (float[] Positions, float[] Normals, float[] Uvs, uint[] Indices) BuildDisplacedGrid(int quadsX, int quadsZ)
    {
        var vx = quadsX + 1;
        var vz = quadsZ + 1;
        var vCount = vx * vz;
        var positions = new float[vCount * 3];
        var normals = new float[vCount * 3];
        var uvs = new float[vCount * 2];

        for (var z = 0; z < vz; z++)
        {
            var v = z / (float)quadsZ;
            var pz = (v - 0.5f) * 20f;
            for (var x = 0; x < vx; x++)
            {
                var u = x / (float)quadsX;
                var px = (u - 0.5f) * 20f;
                var py = MathF.Sin(px * 0.7f) * MathF.Cos(pz * 0.6f) * 1.25f + MathF.Sin((px + pz) * 0.35f) * 0.4f;
                var dx = 0.7f * MathF.Cos(px * 0.7f) * MathF.Cos(pz * 0.6f) * 1.25f + 0.35f * MathF.Cos((px + pz) * 0.35f) * 0.4f;
                var dz = -0.6f * MathF.Sin(px * 0.7f) * MathF.Sin(pz * 0.6f) * 1.25f + 0.35f * MathF.Cos((px + pz) * 0.35f) * 0.4f;
                var n = Vector3.Normalize(new Vector3(-dx, 1f, -dz));

                var idx = z * vx + x;
                positions[idx * 3] = px;
                positions[idx * 3 + 1] = py;
                positions[idx * 3 + 2] = pz;
                normals[idx * 3] = n.X;
                normals[idx * 3 + 1] = n.Y;
                normals[idx * 3 + 2] = n.Z;
                uvs[idx * 2] = u;
                uvs[idx * 2 + 1] = v;
            }
        }

        var indices = new uint[quadsX * quadsZ * 6];
        var dst = 0;
        for (var z = 0; z < quadsZ; z++)
        {
            for (var x = 0; x < quadsX; x++)
            {
                var i00 = (uint)(z * vx + x);
                var i10 = i00 + 1u;
                var i01 = i00 + (uint)vx;
                var i11 = i01 + 1u;
                indices[dst++] = i00;
                indices[dst++] = i01;
                indices[dst++] = i10;
                indices[dst++] = i10;
                indices[dst++] = i01;
                indices[dst++] = i11;
            }
        }

        return (positions, normals, uvs, indices);
    }

    // Welded poles with `segments` interior latitude rings yield exactly 2 * segments^2 watertight triangles.
    private static (float[] Positions, uint[] Indices) BuildClosedUvSphere(int segments, float radius = 1.5f)
    {
        var interiorRings = segments;
        var latIntervals = interiorRings + 1;
        var vCount = 2 + interiorRings * segments;
        var positions = new float[vCount * 3];

        positions[0] = 0f; positions[1] = radius; positions[2] = 0f;
        var southPole = vCount - 1;
        positions[southPole * 3] = 0f; positions[southPole * 3 + 1] = -radius; positions[southPole * 3 + 2] = 0f;

        var vIdx = 1;
        for (var r = 1; r <= interiorRings; r++)
        {
            var phi = MathF.PI * r / latIntervals;
            var sinPhi = MathF.Sin(phi);
            var cosPhi = MathF.Cos(phi);
            for (var s = 0; s < segments; s++)
            {
                var theta = 2f * MathF.PI * s / segments;
                var wobble = 1f + 0.08f * MathF.Sin(theta * 3f) * sinPhi;
                var rad = radius * wobble;
                positions[vIdx * 3] = rad * sinPhi * MathF.Cos(theta);
                positions[vIdx * 3 + 1] = rad * cosPhi;
                positions[vIdx * 3 + 2] = rad * sinPhi * MathF.Sin(theta);
                vIdx++;
            }
        }

        var triCount = 2 * segments * segments;
        var indices = new uint[triCount * 3];
        var dst = 0;

        for (var s = 0; s < segments; s++)
        {
            var next = (s + 1) % segments;
            indices[dst++] = 0u;
            indices[dst++] = (uint)(1 + next);
            indices[dst++] = (uint)(1 + s);
        }

        for (var r = 0; r < interiorRings - 1; r++)
        {
            var rowA = 1 + r * segments;
            var rowB = rowA + segments;
            for (var s = 0; s < segments; s++)
            {
                var next = (s + 1) % segments;
                var a0 = (uint)(rowA + s);
                var a1 = (uint)(rowA + next);
                var b0 = (uint)(rowB + s);
                var b1 = (uint)(rowB + next);
                indices[dst++] = a0;
                indices[dst++] = a1;
                indices[dst++] = b0;
                indices[dst++] = a1;
                indices[dst++] = b1;
                indices[dst++] = b0;
            }
        }

        var lastRow = 1 + (interiorRings - 1) * segments;
        for (var s = 0; s < segments; s++)
        {
            var next = (s + 1) % segments;
            indices[dst++] = (uint)southPole;
            indices[dst++] = (uint)(lastRow + s);
            indices[dst++] = (uint)(lastRow + next);
        }

        return (positions, indices);
    }

    private static BenchCaseResult RunClusterDag(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (qx, qz, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (32, 32, 1, 3),
            BenchTier.Heavy => (128, 256, 1, 2),
            _ => (256, 512, 0, 1),
        };

        var (positions, _, uvs, indices) = BuildDisplacedGrid(qx, qz);
        var triCount = indices.Length / 3;
        var source = new MeshSource(positions, [new MeshSourceSection("bench", indices)], uvs);
        var opts = new ClusterDagOptions(Streaming: true);
        var clusterCount = 0;
        var pageCount = 0;

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: triCount,
            step: _ =>
            {
                var dag = ClusterDagBuilder.Build(source, opts);
                clusterCount = dag.Clusters.Length / 4;
                pageCount = dag.Pages?.Count ?? 0;
            },
            ct: ct);

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["triangles"] = triCount,
                ["clusters"] = clusterCount,
                ["pages"] = pageCount,
            },
        };
    }

    private static BenchCaseResult RunMeshSdf(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (segments, resolution, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (16, 16, 1, 3),
            BenchTier.Heavy => (64, 48, 1, 2),
            _ => (128, 64, 0, 1),
        };

        var (positions, indices) = BuildClosedUvSphere(segments);
        var triCount = indices.Length / 3;
        var voxels = resolution * resolution * resolution;
        var actualVoxels = 0;

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: voxels,
            step: _ =>
            {
                var sdf = MeshSdfBaker.Bake(positions, indices, resolution: resolution)
                    ?? throw new InvalidOperationException("MeshSdfBaker returned null for closed sphere.");
                actualVoxels = sdf.SizeX * sdf.SizeY * sdf.SizeZ;
            },
            ct: ct);

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["triangles"] = triCount,
                ["resolution"] = resolution,
                ["voxels"] = actualVoxels,
            },
        };
    }

    private static BenchCaseResult RunTangents(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (qx, qz, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (32, 32, 1, 5),
            BenchTier.Heavy => (128, 256, 1, 3),
            _ => (256, 512, 1, 2),
        };

        var (positions, normals, uvs, indices) = BuildDisplacedGrid(qx, qz);
        var corners = indices.Length;
        var triCount = corners / 3;
        var cornerPos = new float[corners * 3];
        var cornerNorm = new float[corners * 3];
        var cornerUv = new float[corners * 2];

        for (var c = 0; c < corners; c++)
        {
            var vi = (int)indices[c];
            cornerPos[c * 3] = positions[vi * 3];
            cornerPos[c * 3 + 1] = positions[vi * 3 + 1];
            cornerPos[c * 3 + 2] = positions[vi * 3 + 2];
            cornerNorm[c * 3] = normals[vi * 3];
            cornerNorm[c * 3 + 1] = normals[vi * 3 + 1];
            cornerNorm[c * 3 + 2] = normals[vi * 3 + 2];
            cornerUv[c * 2] = uvs[vi * 2];
            cornerUv[c * 2 + 1] = uvs[vi * 2 + 1];
        }

        var tangentLen = 0;
        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: triCount,
            step: _ =>
            {
                var tangents = TangentGenerator.GenerateCornerTangents(cornerPos, cornerNorm, cornerUv);
                tangentLen = tangents.Length;
            },
            ct: ct);

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["triangles"] = triCount,
                ["corners"] = corners,
                ["outputFloats"] = tangentLen,
            },
        };
    }

    private static BenchCaseResult RunImageMipmap(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (size, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (128, 1, 4),
            BenchTier.Heavy => (1024, 1, 3),
            _ => (2048, 1, 2),
        };

        var pixelCount = size * size;
        var rgba = new byte[pixelCount * 4];
        for (var y = 0; y < size; y++)
        {
            var rowOff = y * size * 4;
            for (var x = 0; x < size; x++)
            {
                var at = rowOff + x * 4;
                var hash = unchecked((uint)((x * 73856093) ^ (y * 19349663)));
                var checker = ((x >> 4) ^ (y >> 4)) & 1;
                rgba[at] = (byte)((x * 255 / size + (hash & 31)) & 255);
                rgba[at + 1] = (byte)((y * 255 / size + ((hash >> 5) & 31)) & 255);
                rgba[at + 2] = (byte)(checker != 0 ? 180 + ((hash >> 10) & 63) : 40 + ((hash >> 10) & 63));
                rgba[at + 3] = 255;
            }
        }

        var pngBytes = 0;
        var mipBytes = 0;
        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: pixelCount,
            step: _ =>
            {
                var encoded = ImporterPng.EncodeRgba8(size, size, rgba);
                var decoded = ImporterPng.Decode(encoded);
                var mips = MipmapGenerator.GeneratePackedMipChain(decoded.Pixels, decoded.Width, decoded.Height, targetSize: size);
                pngBytes = encoded.Length;
                mipBytes = mips.Length;
            },
            ct: ct);

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["width"] = size,
                ["height"] = size,
                ["pngBytes"] = pngBytes,
                ["mipBytes"] = mipBytes,
            },
        };
    }

    private static byte[] BuildSyntheticGlb(int nodeCount, int primsPerNode, int quadsX, int quadsZ, out int totalTris)
    {
        var (basePos, baseNorm, baseUv, baseIdx) = BuildDisplacedGrid(quadsX, quadsZ);
        var vCount = basePos.Length / 3;
        var posBytes = vCount * 3 * sizeof(float);
        var normBytes = vCount * 3 * sizeof(float);
        var uvBytes = vCount * 2 * sizeof(float);
        var idxBytes = baseIdx.Length * sizeof(uint);
        var primTotalBytes = posBytes + normBytes + uvBytes + idxBytes;
        var totalPrims = nodeCount * primsPerNode;
        totalTris = totalPrims * (baseIdx.Length / 3);

        var bin = new byte[totalPrims * primTotalBytes];
        var bufferViews = new JsonArray();
        var accessors = new JsonArray();
        var meshes = new JsonArray();
        var nodes = new JsonArray();
        var sceneNodes = new JsonArray();

        var offset = 0;
        var shiftedPos = new float[basePos.Length];

        for (var n = 0; n < nodeCount; n++)
        {
            var primArr = new JsonArray();
            for (var p = 0; p < primsPerNode; p++)
            {
                var dx = n * 22f;
                var dz = p * 22f;
                float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
                float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
                for (var i = 0; i < vCount; i++)
                {
                    var x = basePos[i * 3] + dx;
                    var y = basePos[i * 3 + 1];
                    var z = basePos[i * 3 + 2] + dz;
                    shiftedPos[i * 3] = x;
                    shiftedPos[i * 3 + 1] = y;
                    shiftedPos[i * 3 + 2] = z;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                }

                int AppendView(ReadOnlySpan<byte> src, int target)
                {
                    var bvIndex = bufferViews.Count;
                    src.CopyTo(bin.AsSpan(offset, src.Length));
                    bufferViews.Add((JsonNode)new JsonObject
                    {
                        ["buffer"] = 0,
                        ["byteOffset"] = offset,
                        ["byteLength"] = src.Length,
                        ["target"] = target,
                    });
                    offset += src.Length;
                    return bvIndex;
                }

                var posView = AppendView(MemoryMarshal.AsBytes(shiftedPos.AsSpan()), 34962);
                var normView = AppendView(MemoryMarshal.AsBytes(baseNorm.AsSpan()), 34962);
                var uvView = AppendView(MemoryMarshal.AsBytes(baseUv.AsSpan()), 34962);
                var idxView = AppendView(MemoryMarshal.AsBytes(baseIdx.AsSpan()), 34963);

                var posAcc = accessors.Count;
                accessors.Add((JsonNode)new JsonObject
                {
                    ["bufferView"] = posView,
                    ["componentType"] = 5126,
                    ["count"] = vCount,
                    ["type"] = "VEC3",
                    ["min"] = new JsonArray(minX, minY, minZ),
                    ["max"] = new JsonArray(maxX, maxY, maxZ),
                });
                var normAcc = accessors.Count;
                accessors.Add((JsonNode)new JsonObject
                {
                    ["bufferView"] = normView,
                    ["componentType"] = 5126,
                    ["count"] = vCount,
                    ["type"] = "VEC3",
                });
                var uvAcc = accessors.Count;
                accessors.Add((JsonNode)new JsonObject
                {
                    ["bufferView"] = uvView,
                    ["componentType"] = 5126,
                    ["count"] = vCount,
                    ["type"] = "VEC2",
                });
                var idxAcc = accessors.Count;
                accessors.Add((JsonNode)new JsonObject
                {
                    ["bufferView"] = idxView,
                    ["componentType"] = 5125,
                    ["count"] = baseIdx.Length,
                    ["type"] = "SCALAR",
                });

                primArr.Add((JsonNode)new JsonObject
                {
                    ["attributes"] = new JsonObject
                    {
                        ["POSITION"] = posAcc,
                        ["NORMAL"] = normAcc,
                        ["TEXCOORD_0"] = uvAcc,
                    },
                    ["indices"] = idxAcc,
                });
            }

            meshes.Add((JsonNode)new JsonObject
            {
                ["name"] = string.Create(CultureInfo.InvariantCulture, $"Mesh_{n}"),
                ["primitives"] = primArr,
            });
            nodes.Add((JsonNode)new JsonObject
            {
                ["name"] = string.Create(CultureInfo.InvariantCulture, $"Node_{n}"),
                ["mesh"] = n,
                ["translation"] = new JsonArray(n * 2.0, 0.0, 0.0),
            });
            sceneNodes.Add((JsonNode)n);
        }

        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = sceneNodes }),
            ["nodes"] = nodes,
            ["meshes"] = meshes,
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length }),
            ["bufferViews"] = bufferViews,
            ["accessors"] = accessors,
        };

        var jsonRaw = Encoding.UTF8.GetBytes(JsonUtil.ToCompactJson(root));
        var jsonPadded = (jsonRaw.Length + 3) & ~3;
        var binPadded = (bin.Length + 3) & ~3;
        var totalLen = 12 + 8 + jsonPadded + 8 + binPadded;
        var glb = new byte[totalLen];

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), 0x46546C67u); // "glTF"
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLen);

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12, 4), (uint)jsonPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16, 4), 0x4E4F534Au); // "JSON"
        jsonRaw.CopyTo(glb.AsSpan(20));
        for (var i = jsonRaw.Length; i < jsonPadded; i++)
            glb[20 + i] = (byte)' ';

        var binHdr = 20 + jsonPadded;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binHdr, 4), (uint)binPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binHdr + 4, 4), 0x004E4942u); // "BIN\0"
        bin.CopyTo(glb.AsSpan(binHdr + 8));

        return glb;
    }

    private static BenchCaseResult RunGltfParse(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        const int nodeCount = 4;
        const int primsPerNode = 2;
        var (qx, qz, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (8, 8, 1, 5),      // 8 * 128 = 1,024 tris
            BenchTier.Heavy => (32, 64, 1, 4),    // 8 * 4,096 = 32,768 tris
            _ => (64, 128, 1, 3),                 // 8 * 16,384 = 131,072 tris
        };

        var glb = BuildSyntheticGlb(nodeCount, primsPerNode, qx, qz, out var totalTris);
        var accessorCount = 0;
        double checksum = 0.0;

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: totalTris,
            step: _ =>
            {
                var doc = GltfDocument.Parse(glb);
                accessorCount = doc.Accessors.Count;
                var sum = 0.0;
                foreach (var mesh in doc.Meshes)
                {
                    foreach (var prim in mesh.Primitives)
                    {
                        foreach (var accIdx in prim.Attributes.Values)
                        {
                            var floats = doc.ReadAccessorAsFloats(accIdx);
                            if (floats.Length > 0) sum += floats[0];
                        }
                        if (prim.Indices is int idxAcc)
                        {
                            var idxs = doc.ReadAccessorAsUInt32(idxAcc);
                            if (idxs.Length > 0) sum += idxs[^1];
                        }
                    }
                }
                checksum = sum;
            },
            ct: ct);

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["triangles"] = totalTris,
                ["glbBytes"] = glb.Length,
                ["nodes"] = nodeCount,
                ["primitives"] = nodeCount * primsPerNode,
                ["accessors"] = accessorCount,
                ["checksum"] = checksum,
            },
        };
    }

    // -------------------------------------------------------------------------
    // Lightmap Baker
    // -------------------------------------------------------------------------

    private static BenchCaseResult RunLightmapBake(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (instCount, atlasSize, samples, bounces, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (4, 64, 4, 1, 1, 2),
            BenchTier.Heavy => (24, 256, 16, 2, 0, 1),
            _ => (64, 512, 64, 3, 0, 1),
        };

        var box = Primitives.CreateBox(0.5f, 0.5f, 0.5f);
        var instances = new List<LightmapBakeInstance>(instCount);
        var cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(instCount - 1)));
        var floorExtent = MathF.Max(4f, cols * 2.2f);

        instances.Add(new LightmapBakeInstance
        {
            Id = 1ul,
            Mesh = box,
            World = [floorExtent, 0f, 0f, 0f, 0f, 0.2f, 0f, -0.1f, 0f, 0f, floorExtent, 0f],
            Albedo = (0.7f, 0.7f, 0.72f),
        });

        var half = (cols - 1) * 0.5f;
        for (var i = 1; i < instCount; i++)
        {
            var idx = i - 1;
            var gx = idx % cols;
            var gz = idx / cols;
            var height = 0.8f + (idx % 3) * 0.5f;
            var r = 0.35f + ((idx * 37) % 10) * 0.05f;
            var g = 0.35f + ((idx * 53) % 10) * 0.05f;
            var b = 0.35f + ((idx * 71) % 10) * 0.05f;
            instances.Add(new LightmapBakeInstance
            {
                Id = (ulong)(i + 1),
                Mesh = box,
                World = [1f, 0f, 0f, (gx - half) * 2f, 0f, height, 0f, height * 0.5f, 0f, 0f, 1f, (gz - half) * 2f],
                Albedo = (r, g, b),
            });
        }

        var input = new LightmapBakeInput
        {
            Instances = instances,
            Lights =
            [
                SceneLight.Directional(new(0.35f, 0.88f, 0.32f), new(3.0f, 2.8f, 2.5f)),
                SceneLight.Point(new(0f, 3.5f, 0f), new(6.0f, 5.2f, 4.4f), range: floorExtent, castShadows: true),
            ],
            Settings = new LightmapBakeSettings
            {
                AtlasSize = atlasSize,
                TexelsPerUnit = 4f,
                Samples = samples,
                Bounces = bounces,
                BakeDirect = true,
                ProbeSpacing = MathF.Max(2f, floorExtent * 0.35f),
            },
        };

        LightmapBakeStats? lastStats = null;
        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: (double)atlasSize * atlasSize,
            step: _ =>
            {
                var baked = LightmapBaker.Bake(input);
                lastStats = baked.Stats;
            },
            ct: ct);

        var bakedTexels = Math.Max(1.0, lastStats?.BakedTexels ?? 0);
        var updatedStats = res.Stats with
        {
            ItemsPerSec = res.Stats.MeanMs > 0.0 ? bakedTexels * (1000.0 / res.Stats.MeanMs) : 0.0,
        };
        return res with
        {
            ItemsPerSample = bakedTexels,
            Stats = updatedStats,
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["instances"] = instCount,
                ["atlasSize"] = atlasSize,
                ["samples"] = samples,
                ["bounces"] = bounces,
                ["atlases"] = lastStats?.AtlasCount ?? 0,
                ["bakedTexels"] = lastStats?.BakedTexels ?? 0,
                ["probes"] = lastStats?.ProbeCount ?? 0,
                ["triangles"] = lastStats?.TotalTriangles ?? 0,
            },
        };
    }

    // -------------------------------------------------------------------------
    // UI Layout & Paint (with Memo BuildBoundary)
    // -------------------------------------------------------------------------

    private static BenchCaseResult RunUiLayoutPaint(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        var (targetNodes, sectionCount, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (200, 4, 1, 5),
            BenchTier.Heavy => (4_000, 20, 1, 4),
            _ => (20_000, 50, 1, 3),
        };

        EnsureBundledFonts();
        using var engine = TextEngine.Create(new NativeTextBackend());
        using var atlas = new GlyphAtlas(engine);
        var list = new UiInstanceList();

        var labelStyle = new TextStyle("ui", 11, 14);
        var rootStyle = new UiStyle
        {
            Width = 1280,
            Height = 720,
            FlexDirection = FlexDirection.Column,
            Padding = 8,
            Gap = 4,
            Background = new UiColor(0.08, 0.09, 0.11, 1.0),
        };
        var sectionStyle = new UiStyle
        {
            FlexDirection = FlexDirection.Row,
            FlexWrap = FlexWrap.Wrap,
            Padding = 4,
            Gap = 2,
            Background = new UiColor(0.12, 0.14, 0.17, 1.0),
            Border = new UiBorder(1, new UiColor(0.22, 0.25, 0.30, 1.0)),
            Radius = 4,
        };
        var cardEvenStyle = new UiStyle
        {
            Width = 48,
            Height = 18,
            FlexDirection = FlexDirection.Row,
            Padding = Edges.Symmetric(2, 4),
            Gap = 2,
            Background = new UiColor(0.18, 0.22, 0.28, 1.0),
            Radius = 2,
        };
        var cardOddStyle = new UiStyle
        {
            Width = 48,
            Height = 18,
            FlexDirection = FlexDirection.Row,
            Padding = Edges.Symmetric(2, 4),
            Gap = 2,
            Background = new UiColor(0.20, 0.26, 0.32, 1.0),
            Radius = 2,
        };
        var badgeStyle = new UiStyle
        {
            Width = 8,
            Height = 12,
            Background = new UiColor(0.35, 0.72, 0.95, 1.0),
            Radius = 2,
        };
        string[] labels = ["OK", "RUN", "IO", "GPU", "CPU", "ECS", "UI", "NET"];

        // Distribute (targetNodes - 1 - sectionCount) leaf/card nodes evenly across memoized sections.
        var bodyBudget = Math.Max(sectionCount, targetNodes - 1 - sectionCount);
        var perSection = bodyBudget / sectionCount;
        var extra = bodyBudget % sectionCount;
        var sectionKeys = new string[sectionCount];
        for (var s = 0; s < sectionCount; s++)
            sectionKeys[s] = string.Create(CultureInfo.InvariantCulture, $"section:{s}");

        var version = 0;
        var actualNodeCount = 1 + sectionCount + bodyBudget;

        UiNode BuildSection(int secIdx, int budget, int depVersion)
        {
            // Keep structure purely a function of (secIdx, budget, depVersion) so stale-boundary checks always match.
            var children = new List<UiNode>(budget);
            var remaining = budget;
            var itemIdx = 0;
            while (remaining > 0)
            {
                var key = string.Create(CultureInfo.InvariantCulture, $"c{itemIdx}");
                var isEven = ((itemIdx + depVersion) & 1) == 0;
                if (remaining >= 3)
                {
                    children.Add(new UiNode
                    {
                        Key = key,
                        Style = isEven ? cardEvenStyle : cardOddStyle,
                        Children =
                        [
                            new UiNode { Key = "b", Style = badgeStyle },
                            new UiNode
                            {
                                Key = "t",
                                Text = new UiText(labels[(secIdx + itemIdx + depVersion) & 7], labelStyle),
                            },
                        ],
                    });
                    remaining -= 3;
                }
                else
                {
                    children.Add(new UiNode
                    {
                        Key = key,
                        Style = isEven ? cardEvenStyle : cardOddStyle,
                    });
                    remaining--;
                }
                itemIdx++;
            }
            return new UiNode
            {
                Key = sectionKeys[secIdx],
                Style = sectionStyle,
                Children = children,
            };
        }

        var tree = new UiTree(
            ctx =>
            {
                var secNodes = new UiNode[sectionCount];
                var v = version;
                for (var s = 0; s < sectionCount; s++)
                {
                    var secIdx = s;
                    var budget = perSection + (s < extra ? 1 : 0);
                    secNodes[s] = ctx.Memo(sectionKeys[s], in v, () => BuildSection(secIdx, budget, v));
                }
                return new UiNode
                {
                    Key = "root",
                    Style = rootStyle,
                    Children = secNodes,
                };
            },
            width: 1280,
            height: 720);

        var target = new UiPaintTarget(1280, 720, 1.0, atlas);
        var laidOutCount = 0;

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: actualNodeCount,
            step: _ =>
            {
                version++;
                tree.Invalidate();
                tree.Build();
                laidOutCount = tree.Layout(engine).Count;
                tree.Paint(list, target);
            },
            ct: ct);

        // Measure steady-state Memo BuildBoundary hit path with unchanged deps (safe under ICICLE_CHECK_BOUNDARIES=1).
        var memoIters = Math.Max(1, iterations ?? defIters);
        double memoTotalMs = 0.0;
        for (var i = 0; i < memoIters; i++)
        {
            ct.ThrowIfCancellationRequested();
            var t0 = Stopwatch.GetTimestamp();
            tree.Invalidate();
            tree.Build();
            tree.Layout(engine);
            tree.Paint(list, target);
            memoTotalMs += (Stopwatch.GetTimestamp() - t0) * SubTicksToMs;
        }
        var memoHitMs = memoTotalMs / memoIters;
        var memoSpeedup = memoHitMs > 0.0 ? res.Stats.MeanMs / memoHitMs : 0.0;

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["nodes"] = actualNodeCount,
                ["laidOut"] = laidOutCount,
                ["sections"] = sectionCount,
                ["memoHitMs"] = memoHitMs,
                ["memoSpeedup"] = memoSpeedup,
            },
        };
    }

    // -------------------------------------------------------------------------
    // Text Shaping & Rasterization
    // -------------------------------------------------------------------------

    private static BenchCaseResult RunTextShapeRaster(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int? warmup,
        int? iterations,
        CancellationToken ct)
    {
        const int shapeCacheCapacity = 4096;
        var (runCount, defWarmup, defIters) = tier switch
        {
            BenchTier.Smoke => (64, 1, 3),
            BenchTier.Heavy => (2_000, 1, 3),
            _ => (10_000, 1, 2),
        };

        EnsureBundledFonts();
        using var engine = TextEngine.Create(new NativeTextBackend());

        // Built-in families bind Inter + Noto Sans SC ("ui") and JetBrains Mono + Noto Sans SC ("mono").
        ShapeStyle[] styles =
        [
            new("ui", 13.0),
            new("mono", 12.0),
            new("ui", 15.0),
            new("mono", 14.0),
        ];
        uint[] size26_6 = [13u * 64u, 12u * 64u, 15u * 64u, 14u * 64u];

        string[] cjkSnippets =
        [
            "渲染管线", "物理引擎", "场景节点", "材质贴图",
            "帧率统计", "阴影计算", "骨骼动画", "字体缓存",
        ];

        var wCount = warmup ?? defWarmup;
        var iCount = Math.Max(1, iterations ?? defIters);
        var totalRunsLong = ((long)wCount + iCount) * runCount;
        if (totalRunsLong > Array.MaxLength)
            throw CliFlagParser.UsageError("text.shape-raster requested too many total runs for a single benchmark array.");
        var totalRuns = (int)totalRunsLong;
        var texts = new string[totalRuns];
        for (var i = 0; i < totalRuns; i++)
        {
            texts[i] = string.Create(
                CultureInfo.InvariantCulture,
                $"Run#{i:D6} {cjkSnippets[i & 7]} val={(i * 17) % 997:D3}");
        }

        var batchIdx = 0;
        long totalGlyphs = 0;
        long rasterizedCount = 0;

        var res = BenchMeasure.RunLoop(
            spec,
            tier,
            defWarmup,
            defIters,
            warmup,
            iterations,
            itemsPerSample: runCount,
            step: _ =>
            {
                var start = (int)((long)batchIdx++ * runCount);
                long glyphs = 0;
                long rasters = 0;
                var seen = new HashSet<(int Instance, int Glyph, uint Size)>();

                for (var i = 0; i < runCount; i++)
                {
                    var sIdx = i & 3;
                    var shaped = engine.Shape(texts[start + i], styles[sIdx]);
                    glyphs += shaped.Count;

                    var sz = size26_6[sIdx];
                    var bin = (uint)(i & 3);
                    for (var g = 0; g < shaped.Count; g++)
                    {
                        var sg = shaped[g];
                        if (sg.Glyph != 0 && seen.Add((sg.Instance, sg.Glyph, sz)))
                        {
                            var bmp = engine.Rasterize(sg.Instance, (uint)sg.Glyph, sz, bin);
                            if (bmp.Width >= 0) rasters++;
                        }
                    }
                }

                totalGlyphs = glyphs;
                rasterizedCount = rasters;
            },
            ct: ct);

        // Measure warm ShapeCache hits over the newest window still resident in the 4096-entry LRU.
        var warmCount = Math.Min(runCount, shapeCacheCapacity);
        var warmStart = totalRuns - warmCount;
        var wt0 = Stopwatch.GetTimestamp();
        long warmGlyphs = 0;
        for (var i = 0; i < warmCount; i++)
        {
            var globalIdx = warmStart + i;
            warmGlyphs += engine.Shape(texts[globalIdx], styles[(globalIdx - (totalRuns - runCount)) & 3]).Count;
        }
        var warmMs = (Stopwatch.GetTimestamp() - wt0) * SubTicksToMs;

        return res with
        {
            Counters = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["runs"] = runCount,
                ["glyphs"] = totalGlyphs,
                ["rasterizedUnique"] = rasterizedCount,
                ["warmRuns"] = warmCount,
                ["warmGlyphs"] = warmGlyphs,
                ["warmMs"] = warmMs,
                ["shapeCacheCapacity"] = shapeCacheCapacity,
            },
        };
    }
}
