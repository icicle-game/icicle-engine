using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>How many planets the orrery carries, and how far it reaches as it grows and shrinks to them.</summary>
[IcicleComponent("orrery.Orrery")]
public partial struct OrreryComponent
{
    [IcicleField(Default = 8u)]
    public uint Planets;

    public float Reach;
}

/// <summary>Turns its Entity about its own Y axis, itself tilted about X: radians, and radians per second.</summary>
[IcicleComponent("orrery.Turn")]
public partial struct TurnComponent
{
    public float Tilt;
    public float Phase;
    public float Speed;
}

/// <summary>The root of one planet's machinery, which everything it carries hangs from.</summary>
[IcicleComponent("orrery.Branch")]
public partial struct BranchComponent
{
    public uint Planet;
}

/// <summary>Carries a Camera around the orrery, as far off as it takes to see all of it.</summary>
[IcicleComponent("orrery.Orbit")]
public partial struct OrreryOrbitComponent
{
    [IcicleField(Default = 150f)]
    public float Seconds;

    [IcicleField(Default = 0.5f)]
    public float Elevation;

    [IcicleField(Default = 1.85f)]
    public float Margin;
}

public static class Game
{
    private static readonly FieldSchema MeshField = FieldSchema.AssetRef("icicle.mesh");
    private static readonly FieldSchema MaterialField = FieldSchema.AssetRef("icicle.material");

    /// <summary>How many planets the orrery carries, and how far it reaches as it grows and shrinks to them.</summary>
    public static ComponentDefinition<OrreryComponent> Orrery => OrreryComponent.Definition;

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
    public static ComponentDefinition<TurnComponent> Turn => TurnComponent.Definition;

    /// <summary>The root of one planet's machinery, which everything it carries hangs from.</summary>
    public static ComponentDefinition<BranchComponent> Branch => BranchComponent.Definition;

    /// <summary>As wide as the orrery reaches, such as the table it stands on.</summary>
    public static ComponentDefinition Spread { get; } = ComponentDefinition.DefineTag("orrery.Spread");

    /// <summary>Carries a Camera around the orrery, as far off as it takes to see all of it.</summary>
    public static ComponentDefinition<OrreryOrbitComponent> Orbit => OrreryOrbitComponent.Definition;

    private sealed class StageState
    {
        public required Func<double> Now { get; init; }
        public double Began;
        public double Frame;
        public double Step;
        public double ShownAt;
        public string Shown = string.Empty;
        public readonly HashSet<uint> ThereScratch = new(Most + 1);
    }

    private static readonly ObjectResourceDefinition<StageState> Stage =
        ResourceDefinition.DefineObject<StageState>("orrery.Stage", state: false);

    private sealed class PartsData
    {
        public uint Rod, Collar, Rail, Band, Gear, Pinion, Moon, Star;
        public uint Brass, Steel, Pearl, Gold, Glow, Dust;
        public uint[] Planets = [];
        public uint[] Rocks = [];
        public uint[] Stones = [];
    }

    private const int Most = 14;
    private const uint Sky = 1000u;
    private const double Tau = 2.0 * Math.PI;
    private const double Golden = 2.399963;
    private const double Height = 1.8;
    private static readonly float Sqrt12 = (float)(1.0 / Math.Sqrt(2.0));
    private static readonly Vector4 IdentityRot = new(0f, 0f, 0f, 1f);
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

    private static ComponentInit TxInit(Vector3 at, Vector3 scale) =>
        CoreComponents.Transform.Init(new TransformData(at, IdentityRot, scale));

    private static ComponentInit TurnInit(double tilt = 0.0, double phase = 0.0, double speed = 0.0) =>
        Turn.Init(new TurnComponent { Tilt = (float)tilt, Phase = (float)phase, Speed = (float)speed });

    private static Entity SpawnAxis(Commands cmd, Entity parent, Vector3? at = null, Vector3? scale = null, double tilt = 0.0, double phase = 0.0, double speed = 0.0) =>
        cmd.Spawn(TxInit(at ?? Vector3.Zero, scale ?? Vector3.One), CoreComponents.ChildOf.Init(("parent", parent)), TurnInit(tilt, phase, speed));

    private static Entity SpawnPart(Commands cmd, Entity parent, Vector3? at, Vector3 scale, uint mesh, uint material) =>
        cmd.Spawn(
            TxInit(at ?? Vector3.Zero, scale),
            CoreComponents.ChildOf.Init(("parent", parent)),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));

    private static Entity SpawnWheel(Commands cmd, Entity parent, Vector3? at, Vector3 scale, double tilt, double phase, double speed, uint mesh, uint material) =>
        cmd.Spawn(
            TxInit(at ?? Vector3.Zero, scale),
            CoreComponents.ChildOf.Init(("parent", parent)),
            TurnInit(tilt, phase, speed),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));

    private static void GrowBranch(Commands cmd, Entity root, PartsData p, int planet)
    {
        var random = Randoms((uint)planet);
        var orbit = OrbitOf(planet);
        var speed = SpeedOf(planet);
        var height = 1.42 - 0.075 * planet;
        SpawnPart(cmd, root, new Vector3(0f, 0.012f, 0f), new Vector3((float)orbit), p.Rail, p.Brass);

        var arm = SpawnAxis(cmd, root, new Vector3(0f, (float)height, 0f), phase: planet * Golden, speed: speed);
        var wide = 0.44 + 0.04 * planet;
        SpawnPart(cmd, arm, null, new Vector3(0.2f, 0.035f, 0.2f), p.Collar, p.Steel);
        SpawnPart(cmd, arm, new Vector3(0f, 0.02f, 0f), new Vector3((float)wide, 0.35f, (float)wide), p.Gear, p.Brass);
        SpawnPart(cmd, arm, null, new Vector3((float)(orbit + 0.12), 0.08f, 0.08f), p.Rod, p.Brass);
        SpawnPart(cmd, arm, null, new Vector3(-1.1f, 0.07f, 0.07f), p.Rod, p.Brass);
        SpawnPart(cmd, arm, new Vector3(-1.1f, 0f, 0f), new Vector3(0.16f), p.Moon, p.Steel);
        SpawnPart(cmd, arm, new Vector3((float)orbit, 0f, 0f), new Vector3(0.085f, 0.09f, 0.085f), p.Collar, p.Steel);
        SpawnPart(cmd, arm, new Vector3((float)orbit, 0f, 0f), new Vector3(0.09f), p.Moon, p.Brass);

        var around = planet * Golden + 1.0;
        var off = wide * (4.0 / 3.0);
        var shaft = new Vector3((float)(off * Math.Cos(around)), (float)(height + 0.02), (float)(-off * Math.Sin(around)));
        var pinion = SpawnWheel(cmd, root, shaft, new Vector3((float)(wide / 3.0), 0.35f, (float)(wide / 3.0)), 0.0, 0.0, -3.0 * speed, p.Pinion, p.Steel);
        var post = SpawnAxis(cmd, pinion, scale: new Vector3(1f, (float)(1.0 / 0.35), 1f));
        cmd.Spawn(
            CoreComponents.Transform.Init(new TransformData(
                Vector3.Zero,
                new Vector4(0f, 0f, -Sqrt12, Sqrt12),
                new Vector3((float)height, 0.12f, 0.12f))),
            CoreComponents.ChildOf.Init(("parent", post)),
            MeshRendererComponents.MeshRenderer.Init(("mesh", p.Rod), ("material", p.Steel)));

        var stem = Height - height;
        cmd.Spawn(
            CoreComponents.Transform.Init(new TransformData(
                new Vector3((float)orbit, 0f, 0f),
                new Vector4(0f, 0f, Sqrt12, Sqrt12),
                new Vector3((float)stem, 0.06f, 0.06f))),
            CoreComponents.ChildOf.Init(("parent", arm)),
            MeshRendererComponents.MeshRenderer.Init(("mesh", p.Rod), ("material", p.Brass)));

        var size = PlanetSizes[planet % 8];
        var carrier = SpawnAxis(cmd, arm, new Vector3((float)orbit, (float)stem, 0f), tilt: 0.1 + 0.3 * random(), speed: -speed);
        var kind = PlanetKinds[planet % 8];
        var planetMesh = kind < p.Planets.Length ? p.Planets[kind] : 0u;
        SpawnWheel(cmd, carrier, null, new Vector3((float)size), 0.0, 0.0, 0.5 + random(), planetMesh, 0u);

        if (planet % 8 == 4 || planet % 8 == 6)
        {
            for (var i = 0; i < RingSpecs.Length; i++)
            {
                var (r, count) = RingSpecs[i];
                var hoop = SpawnAxis(cmd, carrier, speed: 0.5 - 0.15 * i);
                var radius = size * r;
                SpawnPart(cmd, hoop, null, new Vector3((float)radius, 0.6f, (float)radius), p.Band, i != 0 ? p.Pearl : p.Gold);
                for (var g = 0; g < count; g++)
                {
                    var a = (g / (double)count) * Tau;
                    var outR = radius * (1.02 + 0.05 * random());
                    var grain = new Vector3((float)(outR * Math.Cos(a)), 0.02f, (float)(-outR * Math.Sin(a)));
                    var rockMesh = p.Rocks.Length > 0 ? p.Rocks[g % 2] : 0u;
                    SpawnWheel(cmd, hoop, grain, new Vector3(0.022f), 0.0, a, 1.0 + random(), rockMesh, p.Dust);
                }
            }
        }

        var moons = 2 + ((planet * 5) % 4);
        for (var m = 0; m < moons; m++)
        {
            var outR = size + 0.24 + 0.2 * m;
            var tilt = 0.5 * (random() - 0.5);
            var swing = SpawnAxis(cmd, carrier, tilt: tilt, phase: random() * Tau, speed: 1.6 / (1.0 + 0.6 * m));
            SpawnPart(cmd, swing, null, new Vector3((float)outR, 0.028f, 0.028f), p.Rod, p.Brass);
            var at = SpawnAxis(cmd, swing, new Vector3((float)outR, 0f, 0f), tilt: 0.3, speed: 1.2);
            var body = 0.085 + 0.045 * random();
            SpawnWheel(cmd, at, null, new Vector3((float)body), 0.0, 0.0, 0.7, p.Moon, m % 2 != 0 ? p.Pearl : p.Steel);
            for (var n = 0; n < 6; n++)
            {
                var hand = SpawnAxis(cmd, at, phase: (n / 6.0) * Tau, speed: 0.9);
                SpawnWheel(cmd, hand, new Vector3((float)(body + 0.07), 0f, 0f), new Vector3(0.03f), 0.0, 0.0, 3.0, p.Star, p.Gold);
            }
        }

        var belt = SpawnAxis(cmd, root, new Vector3(0f, 0.3f, 0f), phase: planet, speed: 0.35 * speed);
        var stone = p.Stones.Length > 0 ? p.Stones[planet % p.Stones.Length] : 0u;
        var whirls = 9 + planet;
        for (var w = 0; w < whirls; w++)
        {
            var a = ((w + 0.25 * random()) / whirls) * Tau;
            var outR = orbit + 0.8;
            var atPos = new Vector3((float)(outR * Math.Cos(a)), (float)(0.1 * random()), (float)(-outR * Math.Sin(a)));
            var way = w % 2 != 0 ? -1.0 : 1.0;
            var whirl = SpawnAxis(cmd, belt, atPos, tilt: 0.5 * (random() - 0.5), speed: way * (0.5 + 0.4 * random()));
            for (var h = 0; h < 10; h++)
            {
                var far = 0.1 + 0.056 * h;
                var hand = SpawnAxis(cmd, whirl, phase: h * Math.PI - way * h * 0.3, speed: way * 0.1);
                var roll = SpawnAxis(cmd, hand, new Vector3((float)far, 0f, 0f), tilt: 0.9, speed: 1.4 + random());
                for (var k = 0; k < 8; k++)
                {
                    var b = (k / 8.0) * Tau + random();
                    var r = 0.04 + 0.05 * random();
                    var rock = new Vector3((float)(r * Math.Cos(b)), (float)(0.06 * (random() - 0.5)), (float)(-r * Math.Sin(b)));
                    var big = (float)((0.024 + 0.026 * random()) * (1.3 - 0.06 * h));
                    var rockMesh = p.Rocks.Length > 0 ? p.Rocks[k % 2] : 0u;
                    SpawnWheel(cmd, roll, rock, new Vector3(big), random() * Tau, random() * Tau, 2.0 * random(), rockMesh, stone);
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
                var at = new Vector3((float)(r * Math.Cos(a)), (float)(90.0 * y), (float)(r * Math.Sin(a)));
                SpawnPart(cmd, shell, at, new Vector3((float)(0.16 + 0.22 * bright)), p.Star, s % 5 != 0 ? p.Pearl : p.Glow);
            }
        }
    }

    private static readonly SystemDefinition KeysSystem = SystemDefinition.Define(
        "orrery.keys",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(HostInputPlugin.InputFrame),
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
            var input = ctx.Resource<InputFrameStore>("input");
            var events = input.Events;
            for (var i = 0; i < events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                if (events[i] is not KeyInputEvent { Phase: KeyPhase.Down } ke) continue;
                if (ke.Code is "ArrowUp" or "Equal" or "NumpadAdd") change++;
                if (ke.Code is "ArrowDown" or "Minus" or "NumpadSubtract") change--;
            }
            if (change == 0) return;
            ctx.Query("orreries").ForEach((_, row) =>
            {
                var o = row.Get(Orrery);
                o.Planets = (uint)Math.Clamp((int)o.Planets + change, 1, Most);
                row.Set(Orrery, in o);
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
            ["stage"] = SystemParam.ResMut(Stage),
            ["commands"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var there = ctx.Resource<StageState>("stage").ThereScratch;
            var parts = ctx.Query("parts");
            var branches = ctx.Query("branches");
            var cmd = ctx.Commands;

            ctx.Query("orreries").ForEach((e, orow) =>
            {
                var planets = orow.Get(Orrery).Planets;
                there.Clear();
                branches.ForEach((branch, brow) =>
                {
                    var planet = brow.Get(Branch).Planet;
                    if (planet < planets || planet == Sky) there.Add(planet);
                    else cmd.Despawn(branch);
                });
                if (there.Count == planets + 1) return; // the sky and every planet already have a branch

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
                    Branch.Init(new BranchComponent { Planet = planet }),
                    CoreComponents.Transform.Init(TransformData.Identity),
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
                if (!chunk.TryGetColumn(Turn, out var turnCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                var turns = turnCol.AsSpan<TurnComponent>();
                for (var i = from; i < to; i++)
                {
                    ref readonly var t = ref turns[i];
                    var half = (t.Phase + t.Speed * elapsed) * 0.5;
                    var s = Math.Sin(half);
                    var c = Math.Cos(half);
                    var sx = Math.Sin(t.Tilt * 0.5);
                    var cx = Math.Cos(t.Tilt * 0.5);
                    var tx = txCol.Get<TransformData>(i);
                    txCol.Set(i, tx with
                    {
                        Rotation = new Vector4((float)(sx * c), (float)(cx * s), (float)(sx * s), (float)(cx * c)),
                    });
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
                var o = row.Get(Orrery);
                var to = ReachOf((int)o.Planets);
                var reach = o.Reach == 0f ? to : to + (o.Reach - to) * Math.Exp(-2.5 * dt);
                var reachF = (float)reach;
                o.Reach = reachF;
                row.Set(Orrery, in o);

                tables.ForEachChunk((chunk, fromIdx, toIdx) =>
                {
                    if (!chunk.TryGetColumn(CoreComponents.Transform, out var txCol)) return;
                    var scale = new Vector3(reachF);
                    for (var i = fromIdx; i < toIdx; i++)
                        txCol.Set(i, txCol.Get<TransformData>(i) with { Scale = scale });
                });

                var wide = Math.Max(reachF, 9.0);
                cameras.ForEachChunk((chunk, fromIdx, toIdx) =>
                {
                    if (!chunk.TryGetColumn(Orbit, out var oCol) ||
                        !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                    {
                        return;
                    }
                    for (var i = fromIdx; i < toIdx; i++)
                    {
                        var cam = oCol.Get<OrreryOrbitComponent>(i);
                        var turn = 0.4 + (elapsed / cam.Seconds) * Tau;
                        var distance = wide * cam.Margin;
                        var flat = distance * Math.Cos(cam.Elevation);
                        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)turn) *
                                Quaternion.CreateFromAxisAngle(Vector3.UnitX, -cam.Elevation);
                        var tx = txCol.Get<TransformData>(i);
                        txCol.Set(i, tx with
                        {
                            Translation = new Vector3(
                                (float)(flat * Math.Sin(turn)),
                                (float)(distance * Math.Sin(cam.Elevation) - 0.11 * wide),
                                (float)(flat * Math.Cos(turn))),
                            Rotation = new Vector4(q.X, q.Y, q.Z, q.W),
                        });
                    }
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
                var planets = row.Get(Orrery).Planets;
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
            HostInputPlugin.Instance,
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
