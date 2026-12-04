using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Types;

public static class Game
{
    private static readonly FieldSchema MeshField = FieldSchema.AssetRef("icicle.mesh");
    private static readonly FieldSchema MaterialField = FieldSchema.AssetRef("icicle.material");

    /// <summary>How many planets the orrery carries, and how far it reaches as it grows and shrinks to them.</summary>
    public static ComponentDefinition Orrery { get; } = ComponentDefinition.Define(
        "orrery.Orrery",
        ComponentSchema.Create(
            ("planets", FieldSchema.U32.Default(8u)),
            ("reach", FieldSchema.F32)));

    /// <summary>What the orrery is put together from.</summary>
    public static ComponentDefinition Parts { get; } = ComponentDefinition.Define(
        "orrery.Parts",
        ComponentSchema.Create(
            ("rod", MeshField),
            ("collar", MeshField),
            ("rail", MeshField),
            ("band", MeshField),
            ("gear", MeshField),
            ("pinion", MeshField),
            ("moon", MeshField),
            ("star", MeshField),
            ("planets", FieldSchema.Array(MeshField, 4)),
            ("rocks", FieldSchema.Array(MeshField, 2)),
            ("brass", MaterialField),
            ("steel", MaterialField),
            ("pearl", MaterialField),
            ("gold", MaterialField),
            ("glow", MaterialField),
            ("dust", MaterialField),
            ("stones", FieldSchema.Array(MaterialField, 4))));

    /// <summary>Turns its Entity about its own Y axis, itself tilted about X: radians, and radians per second.</summary>
    public static ComponentDefinition Turn { get; } = ComponentDefinition.Define(
        "orrery.Turn",
        ComponentSchema.Create(
            ("tilt", FieldSchema.F32),
            ("phase", FieldSchema.F32),
            ("speed", FieldSchema.F32)));

    /// <summary>The root of one planet's machinery, which everything it carries hangs from.</summary>
    public static ComponentDefinition Branch { get; } = ComponentDefinition.Define(
        "orrery.Branch",
        ComponentSchema.Create(("planet", FieldSchema.U32)));

    /// <summary>As wide as the orrery reaches, such as the table it stands on.</summary>
    public static ComponentDefinition Spread { get; } = ComponentDefinition.DefineTag("orrery.Spread");

    /// <summary>Carries a Camera around the orrery, as far off as it takes to see all of it.</summary>
    public static ComponentDefinition Orbit { get; } = ComponentDefinition.Define(
        "orrery.Orbit",
        ComponentSchema.Create(
            ("seconds", FieldSchema.F32.Default(150f)),
            ("elevation", FieldSchema.F32.Default(0.5f)),
            ("margin", FieldSchema.F32.Default(1.85f))));

    private sealed class StageState
    {
        public required IHostInput? Input { get; init; }
        public required Func<double> Now { get; init; }
        public double Began;
        public double Frame;
        public double Step;
        public double ShownAt;
        public string Shown = string.Empty;
    }

    private static readonly ResourceDefinition Stage =
        ResourceDefinition.DefineObject<StageState>("orrery.Stage", state: false);

    private sealed class PartsData
    {
        public uint Rod, Collar, Rail, Band, Gear, Pinion, Moon, Star;
        public uint Brass, Steel, Pearl, Gold, Glow, Dust;
        public uint[] Planets = [];
        public uint[] Rocks = [];
        public uint[] Stones = [];
    }

    private static readonly int TurnTiltOff = Turn.Schema.GetField("tilt").WordOffset;
    private static readonly int TurnPhaseOff = Turn.Schema.GetField("phase").WordOffset;
    private static readonly int TurnSpeedOff = Turn.Schema.GetField("speed").WordOffset;
    private static readonly int TxRotOff = CoreComponents.Transform.Schema.GetField("rotation").WordOffset;
    private static readonly uint TxRotWMask = CoreComponents.Transform.Schema.GetField("rotation").Field.Mask![3];

    private const int Most = 14;
    private const uint Sky = 1000u;
    private const double Tau = 2.0 * Math.PI;
    private const double Golden = 2.399963;
    private const double Height = 1.8;
    private static readonly float Sqrt12 = (float)(1.0 / Math.Sqrt(2.0));
    private static readonly double[] PlanetSizes = [0.4, 0.5, 0.56, 0.46, 0.86, 0.72, 0.64, 0.58];
    private static readonly int[] PlanetKinds = [3, 0, 2, 3, 0, 1, 2, 1];
    private static readonly (double Radius, int Count)[] RingSpecs = [(1.45, 40), (1.7, 52)];

    private static double OrbitOf(int planet) => 3.1 + 1.6 * planet;
    private static double SpeedOf(int planet) => 0.9 * Math.Pow(OrbitOf(planet) / 3.0, -1.3);
    private static double ReachOf(int planets) => OrbitOf(planets - 1) + 2.0;

    private static uint[] ToUIntArray(object raw)
    {
        if (raw is uint[] ua) return ua;
        var oa = (object[])raw;
        var res = new uint[oa.Length];
        for (var i = 0; i < oa.Length; i++) res[i] = Convert.ToUInt32(oa[i], CultureInfo.InvariantCulture);
        return res;
    }

    private static Func<double> Randoms(uint seed)
    {
        var s = unchecked((seed + 1u) * 0x9e3779b1u);
        return () => Mulberry32.NextDouble(ref s);
    }

    private static ComponentInit TxInit(float[]? at, float[]? scale) => CoreComponents.Transform.Init(
        ("translation", at ?? [0f, 0f, 0f]),
        ("scale", scale ?? [1f, 1f, 1f]));

    private static ComponentInit TurnInit(double tilt = 0.0, double phase = 0.0, double speed = 0.0) => Turn.Init(
        ("tilt", (float)tilt),
        ("phase", (float)phase),
        ("speed", (float)speed));

    private static Entity SpawnAxis(Commands cmd, Entity parent, float[]? at = null, float[]? scale = null, double tilt = 0.0, double phase = 0.0, double speed = 0.0) =>
        cmd.Spawn(TxInit(at, scale), CoreComponents.ChildOf.Init(("parent", parent)), TurnInit(tilt, phase, speed));

    private static Entity SpawnPart(Commands cmd, Entity parent, float[]? at, float[]? scale, uint mesh, uint material) =>
        cmd.Spawn(
            TxInit(at, scale),
            CoreComponents.ChildOf.Init(("parent", parent)),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));

    private static Entity SpawnWheel(Commands cmd, Entity parent, float[]? at, float[]? scale, double tilt, double phase, double speed, uint mesh, uint material) =>
        cmd.Spawn(
            TxInit(at, scale),
            CoreComponents.ChildOf.Init(("parent", parent)),
            TurnInit(tilt, phase, speed),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));

    private static float[] Uniform(double s)
    {
        var f = (float)s;
        return [f, f, f];
    }

    private static void GrowBranch(Commands cmd, Entity root, PartsData p, int planet)
    {
        var random = Randoms((uint)planet);
        var orbit = OrbitOf(planet);
        var speed = SpeedOf(planet);
        var height = 1.42 - 0.075 * planet;
        SpawnPart(cmd, root, [0f, 0.012f, 0f], Uniform(orbit), p.Rail, p.Brass);

        var arm = SpawnAxis(cmd, root, [0f, (float)height, 0f], phase: planet * Golden, speed: speed);
        var wide = 0.44 + 0.04 * planet;
        SpawnPart(cmd, arm, null, [0.2f, 0.035f, 0.2f], p.Collar, p.Steel);
        SpawnPart(cmd, arm, [0f, 0.02f, 0f], [(float)wide, 0.35f, (float)wide], p.Gear, p.Brass);
        SpawnPart(cmd, arm, null, [(float)(orbit + 0.12), 0.08f, 0.08f], p.Rod, p.Brass);
        SpawnPart(cmd, arm, null, [-1.1f, 0.07f, 0.07f], p.Rod, p.Brass);
        SpawnPart(cmd, arm, [-1.1f, 0f, 0f], Uniform(0.16), p.Moon, p.Steel);
        SpawnPart(cmd, arm, [(float)orbit, 0f, 0f], [0.085f, 0.09f, 0.085f], p.Collar, p.Steel);
        SpawnPart(cmd, arm, [(float)orbit, 0f, 0f], Uniform(0.09), p.Moon, p.Brass);

        var around = planet * Golden + 1.0;
        var off = wide * (4.0 / 3.0);
        var shaft = new float[] { (float)(off * Math.Cos(around)), (float)(height + 0.02), (float)(-off * Math.Sin(around)) };
        var pinion = SpawnWheel(cmd, root, shaft, [(float)(wide / 3.0), 0.35f, (float)(wide / 3.0)], 0.0, 0.0, -3.0 * speed, p.Pinion, p.Steel);
        var post = SpawnAxis(cmd, pinion, scale: [1f, (float)(1.0 / 0.35), 1f]);
        cmd.Spawn(
            CoreComponents.Transform.Init(
                ("rotation", new float[] { 0f, 0f, -Sqrt12, Sqrt12 }),
                ("scale", new float[] { (float)height, 0.12f, 0.12f })),
            CoreComponents.ChildOf.Init(("parent", post)),
            MeshRendererComponents.MeshRenderer.Init(("mesh", p.Rod), ("material", p.Steel)));

        var stem = Height - height;
        cmd.Spawn(
            CoreComponents.Transform.Init(
                ("translation", new float[] { (float)orbit, 0f, 0f }),
                ("rotation", new float[] { 0f, 0f, Sqrt12, Sqrt12 }),
                ("scale", new float[] { (float)stem, 0.06f, 0.06f })),
            CoreComponents.ChildOf.Init(("parent", arm)),
            MeshRendererComponents.MeshRenderer.Init(("mesh", p.Rod), ("material", p.Brass)));

        var size = PlanetSizes[planet % 8];
        var carrier = SpawnAxis(cmd, arm, [(float)orbit, (float)stem, 0f], tilt: 0.1 + 0.3 * random(), speed: -speed);
        var kind = PlanetKinds[planet % 8];
        var planetMesh = kind < p.Planets.Length ? p.Planets[kind] : 0u;
        SpawnWheel(cmd, carrier, null, Uniform(size), 0.0, 0.0, 0.5 + random(), planetMesh, 0u);

        if (planet % 8 == 4 || planet % 8 == 6)
        {
            for (var i = 0; i < RingSpecs.Length; i++)
            {
                var (r, count) = RingSpecs[i];
                var hoop = SpawnAxis(cmd, carrier, speed: 0.5 - 0.15 * i);
                var radius = size * r;
                SpawnPart(cmd, hoop, null, [(float)radius, 0.6f, (float)radius], p.Band, i != 0 ? p.Pearl : p.Gold);
                for (var g = 0; g < count; g++)
                {
                    var a = (g / (double)count) * Tau;
                    var outR = radius * (1.02 + 0.05 * random());
                    var grain = new float[] { (float)(outR * Math.Cos(a)), 0.02f, (float)(-outR * Math.Sin(a)) };
                    var rockMesh = p.Rocks.Length > 0 ? p.Rocks[g % 2] : 0u;
                    SpawnWheel(cmd, hoop, grain, Uniform(0.022), 0.0, a, 1.0 + random(), rockMesh, p.Dust);
                }
            }
        }

        var moons = 2 + ((planet * 5) % 4);
        for (var m = 0; m < moons; m++)
        {
            var outR = size + 0.24 + 0.2 * m;
            var tilt = 0.5 * (random() - 0.5);
            var swing = SpawnAxis(cmd, carrier, tilt: tilt, phase: random() * Tau, speed: 1.6 / (1.0 + 0.6 * m));
            SpawnPart(cmd, swing, null, [(float)outR, 0.028f, 0.028f], p.Rod, p.Brass);
            var at = SpawnAxis(cmd, swing, [(float)outR, 0f, 0f], tilt: 0.3, speed: 1.2);
            var body = 0.085 + 0.045 * random();
            SpawnWheel(cmd, at, null, Uniform(body), 0.0, 0.0, 0.7, p.Moon, m % 2 != 0 ? p.Pearl : p.Steel);
            for (var n = 0; n < 6; n++)
            {
                var hand = SpawnAxis(cmd, at, phase: (n / 6.0) * Tau, speed: 0.9);
                SpawnWheel(cmd, hand, [(float)(body + 0.07), 0f, 0f], Uniform(0.03), 0.0, 0.0, 3.0, p.Star, p.Gold);
            }
        }

        var belt = SpawnAxis(cmd, root, [0f, 0.3f, 0f], phase: planet, speed: 0.35 * speed);
        var stone = p.Stones.Length > 0 ? p.Stones[planet % p.Stones.Length] : 0u;
        var whirls = 9 + planet;
        for (var w = 0; w < whirls; w++)
        {
            var a = ((w + 0.25 * random()) / whirls) * Tau;
            var outR = orbit + 0.8;
            var atPos = new float[] { (float)(outR * Math.Cos(a)), (float)(0.1 * random()), (float)(-outR * Math.Sin(a)) };
            var way = w % 2 != 0 ? -1.0 : 1.0;
            var whirl = SpawnAxis(cmd, belt, atPos, tilt: 0.5 * (random() - 0.5), speed: way * (0.5 + 0.4 * random()));
            for (var h = 0; h < 10; h++)
            {
                var far = 0.1 + 0.056 * h;
                var hand = SpawnAxis(cmd, whirl, phase: h * Math.PI - way * h * 0.3, speed: way * 0.1);
                var roll = SpawnAxis(cmd, hand, [(float)far, 0f, 0f], tilt: 0.9, speed: 1.4 + random());
                for (var k = 0; k < 8; k++)
                {
                    var b = (k / 8.0) * Tau + random();
                    var r = 0.04 + 0.05 * random();
                    var rock = new float[] { (float)(r * Math.Cos(b)), (float)(0.06 * (random() - 0.5)), (float)(-r * Math.Sin(b)) };
                    var big = (0.024 + 0.026 * random()) * (1.3 - 0.06 * h);
                    var rockMesh = p.Rocks.Length > 0 ? p.Rocks[k % 2] : 0u;
                    SpawnWheel(cmd, roll, rock, Uniform(big), random() * Tau, random() * Tau, 2.0 * random(), rockMesh, stone);
                }
            }
        }
    }

    private static void GrowSky(Commands cmd, Entity root, PartsData p)
    {
        var random = Randoms(Sky);
        var shell = root;
        for (var i = 0; i < 6; i++)
        {
            shell = SpawnAxis(cmd, shell, tilt: 0.1 * i, speed: 0.004);
            for (var s = 0; s < 120; s++)
            {
                var y = 2.0 * random() - 1.0;
                var a = random() * Tau;
                var r = 90.0 * Math.Sqrt(1.0 - y * y);
                var bv = random();
                var bright = bv * bv * bv * bv;
                var at = new float[] { (float)(r * Math.Cos(a)), (float)(90.0 * y), (float)(r * Math.Sin(a)) };
                SpawnPart(cmd, shell, at, Uniform(0.16 + 0.22 * bright), p.Star, s % 5 != 0 ? p.Pearl : p.Glow);
            }
        }
    }

    private static readonly SystemDefinition KeysSystem = SystemDefinition.Define(
        "orrery.keys",
        on: CoreSchedules.First,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["orreries"] = SystemParam.Query([QueryTerm.Write(Orrery)]),
            ["stage"] = SystemParam.ResMut(Stage),
        },
        run: static ctx =>
        {
            var stage = ctx.Resource<StageState>("stage");
            var now = stage.Now();
            stage.Frame += (now - stage.Began - stage.Frame) * 0.1;
            stage.Began = now;
            var change = 0;
            var events = stage.Input?.Drain();
            if (events is not null)
            {
                for (var i = 0; i < events.Count; i++)
                {
                    if (events[i] is not KeyInputEvent { Phase: KeyPhase.Down } ke) continue;
                    if (ke.Code is "ArrowUp" or "Equal" or "NumpadAdd") change++;
                    if (ke.Code is "ArrowDown" or "Minus" or "NumpadSubtract") change--;
                }
            }
            if (change == 0) return;
            ctx.Query("orreries").ForEach((_, row) =>
            {
                var planets = (int)row.GetField<uint>(Orrery, "planets");
                row.SetField(Orrery, "planets", (uint)Math.Clamp(planets + change, 1, Most));
            });
        });

    private static readonly SystemDefinition GrowSystem = SystemDefinition.Define(
        "orrery.grow",
        on: CoreSchedules.First,
        after: ["orrery.keys"],
        edit: EditPolicy.Skip,
        pinned: true,
        paramsMap: new()
        {
            ["orreries"] = SystemParam.Query([QueryTerm.Read(Orrery)]),
            ["parts"] = SystemParam.Query([QueryTerm.Read(Parts)]),
            ["branches"] = SystemParam.Query([QueryTerm.Read(Branch)]),
            ["commands"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var parts = ctx.Query("parts");
            var branches = ctx.Query("branches");
            var cmd = ctx.Commands;

            ctx.Query("orreries").ForEach((e, orow) =>
            {
                var planets = orow.GetField<uint>(Orrery, "planets");
                var there = new HashSet<uint>();
                branches.ForEach((branch, brow) =>
                {
                    var planet = brow.GetField<uint>(Branch, "planet");
                    if (planet < planets || planet == Sky) there.Add(planet);
                    else cmd.Despawn(branch);
                });

                var p = new PartsData();
                var prow = parts.Get(e);
                if (prow is not null)
                {
                    p.Rod = prow.GetField<uint>(Parts, "rod");
                    p.Collar = prow.GetField<uint>(Parts, "collar");
                    p.Rail = prow.GetField<uint>(Parts, "rail");
                    p.Band = prow.GetField<uint>(Parts, "band");
                    p.Gear = prow.GetField<uint>(Parts, "gear");
                    p.Pinion = prow.GetField<uint>(Parts, "pinion");
                    p.Moon = prow.GetField<uint>(Parts, "moon");
                    p.Star = prow.GetField<uint>(Parts, "star");
                    p.Planets = ToUIntArray(prow.GetField(Parts, "planets"));
                    p.Rocks = ToUIntArray(prow.GetField(Parts, "rocks"));
                    p.Brass = prow.GetField<uint>(Parts, "brass");
                    p.Steel = prow.GetField<uint>(Parts, "steel");
                    p.Pearl = prow.GetField<uint>(Parts, "pearl");
                    p.Gold = prow.GetField<uint>(Parts, "gold");
                    p.Glow = prow.GetField<uint>(Parts, "glow");
                    p.Dust = prow.GetField<uint>(Parts, "dust");
                    p.Stones = ToUIntArray(prow.GetField(Parts, "stones"));
                }

                Entity SpawnBranch(uint planet) => cmd.Spawn(
                    Branch.Init(("planet", planet)),
                    CoreComponents.Transform.Init(),
                    CoreComponents.ChildOf.Init(("parent", e)));

                if (!there.Contains(Sky)) GrowSky(cmd, SpawnBranch(Sky), p);
                for (uint planet = 0; planet < planets; planet++)
                {
                    if (!there.Contains(planet)) GrowBranch(cmd, SpawnBranch(planet), p, (int)planet);
                }
            });
        });

    private static readonly SystemDefinition TurnSystem = SystemDefinition.Define(
        "orrery.turn",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["nodes"] = SystemParam.ParallelQuery(
                [QueryTerm.Read(Turn), QueryTerm.Write(CoreComponents.Transform)],
                slicePartitions: 8),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("nodes").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Turn, out var turnCol) || !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                    return;
                var turnFloats = turnCol.Floats;
                var turnStride = turnCol.StrideWords;
                var txWords = txCol.Words;
                var txStride = txCol.StrideWords;
                for (var i = from; i < to; i++)
                {
                    var tb = i * turnStride;
                    double tilt = turnFloats[tb + TurnTiltOff];
                    double phase = turnFloats[tb + TurnPhaseOff];
                    double speed = turnFloats[tb + TurnSpeedOff];
                    var half = (phase + speed * elapsed) / 2.0;
                    var s = Math.Sin(half);
                    var c = Math.Cos(half);
                    var sx = Math.Sin(tilt / 2.0);
                    var cx = Math.Cos(tilt / 2.0);
                    var rb = i * txStride + TxRotOff;
                    txWords[rb] = BitConverter.SingleToUInt32Bits((float)(sx * c));
                    txWords[rb + 1] = BitConverter.SingleToUInt32Bits((float)(cx * s));
                    txWords[rb + 2] = BitConverter.SingleToUInt32Bits((float)(sx * s));
                    txWords[rb + 3] = BitConverter.SingleToUInt32Bits((float)(cx * c)) ^ TxRotWMask;
                }
            });
        });

    private static readonly SystemDefinition FrameSystem = SystemDefinition.Define(
        "orrery.frame",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["orreries"] = SystemParam.Query([QueryTerm.Write(Orrery)]),
            ["tables"] = SystemParam.Query(
                [QueryTerm.Write(CoreComponents.Transform)],
                new QueryFilter(With: [Spread], Without: [Orbit])),
            ["cameras"] = SystemParam.Query([QueryTerm.Read(Orbit), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var timeWords = ctx.ReadResourceWords("time");
            var dt = (double)BitConverter.UInt32BitsToSingle(timeWords[0]);
            var elapsed = (double)BitConverter.UInt32BitsToSingle(timeWords[1]);
            var tables = ctx.Query("tables");
            var cameras = ctx.Query("cameras");

            ctx.Query("orreries").ForEach((_, row) =>
            {
                var planets = (int)row.GetField<uint>(Orrery, "planets");
                var currentReach = (double)row.GetField<float>(Orrery, "reach");
                var to = ReachOf(planets);
                var reach = currentReach == 0.0 ? to : to + (currentReach - to) * Math.Exp(-2.5 * dt);
                var reachF = (float)reach;
                row.SetField(Orrery, "reach", reachF);

                tables.ForEach((_, trow) =>
                {
                    trow.SetField(CoreComponents.Transform, "scale", new float[] { reachF, reachF, reachF });
                });

                var wide = Math.Max(reachF, 9.0);
                cameras.ForEach((_, crow) =>
                {
                    var seconds = (double)crow.GetField<float>(Orbit, "seconds");
                    var elevation = (double)crow.GetField<float>(Orbit, "elevation");
                    var margin = (double)crow.GetField<float>(Orbit, "margin");

                    var turn = 0.4 + (elapsed / seconds) * Tau;
                    var distance = wide * margin;
                    var flat = distance * Math.Cos(elevation);
                    crow.SetField(CoreComponents.Transform, "translation", new float[]
                    {
                        (float)(flat * Math.Sin(turn)),
                        (float)(distance * Math.Sin(elevation) - 0.11 * wide),
                        (float)(flat * Math.Cos(turn)),
                    });
                    var sy = Math.Sin(turn / 2.0);
                    var cy = Math.Cos(turn / 2.0);
                    var sx = Math.Sin(-elevation / 2.0);
                    var cx = Math.Cos(-elevation / 2.0);
                    crow.SetField(CoreComponents.Transform, "rotation", new float[]
                    {
                        (float)(cy * sx),
                        (float)(sy * cx),
                        (float)(-sy * sx),
                        (float)(cy * cx),
                    });
                });
            });
        });

    private static readonly SystemDefinition OverlaySystem = SystemDefinition.Define(
        "orrery.overlay",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["orreries"] = SystemParam.Query([QueryTerm.Read(Orrery)]),
            ["nodes"] = SystemParam.Query([QueryTerm.Read(Turn)]),
            ["stage"] = SystemParam.ResMut(Stage),
            ["screen"] = SystemParam.Screen(),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var stage = ctx.Resource<StageState>("stage");
            var elapsed = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            var frame = stage.Frame;
            var step = stage.Step;
            if (stage.Shown.Length == 0 || elapsed >= stage.ShownAt + 0.25)
            {
                stage.ShownAt = elapsed;
                var fps = frame > 0.0 ? (int)Math.Round(1000.0 / frame, MidpointRounding.AwayFromZero) : 0;
                stage.Shown = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Frame {frame:F1} ms ({fps} fps), step {step:F1} ms");
            }
            void Show(string key, string text) => ctx.Screen.Print(text, new ScreenPrintOptions
            {
                Key = $"orrery.{key}",
                Duration = Optional<double?>.Some(0.0),
            });
            var count = 0;
            ctx.Query("nodes").ForEachChunk((_, from, to) => count += to - from);
            var turning = count.ToString("N0", CultureInfo.InvariantCulture);
            ctx.Query("orreries").ForEach((_, row) =>
            {
                var planets = row.GetField<uint>(Orrery, "planets");
                Show("count", $"{planets} {(planets == 1u ? "planet" : "planets")}, {turning} nodes");
            });
            Show("times", stage.Shown);
            Show("keys", "Up and Down add and remove a planet");
        });

    /// <summary>A brass orrery: planets, moons, moonlets and rocks on axes that turn on axes that turn.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "orrery",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 640, ["height"] = 360 }),
            RenderPlugins.Default,
        ],
        register:
        [
            Orrery, Parts, Turn, Branch, Spread, Orbit, Stage,
            KeysSystem, GrowSystem, TurnSystem, FrameSystem, OverlaySystem,
        ],
        startSync: static (ctx, _) =>
        {
            Func<double> now = () => ctx.Host.Now() ?? 0.0;
            var stage = new StageState
            {
                Input = ctx.Host.Input,
                Now = now,
                Began = now(),
            };
            ctx.World.InsertObjectResource(Stage, stage);
            ctx.OnStep(() =>
            {
                stage.Step += (now() - stage.Began - stage.Step) * 0.1;
            });
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.55f, 0.75f, 0.4f],
                    [3.6f, 3.2f, 2.7f],
                    [0.3f, 0.36f, 0.55f],
                    [0.16f, 0.11f, 0.07f]));
        });
}
