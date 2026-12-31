using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Core;
using Icicle.Render;

/// <summary>How many planets the orrery carries, and how far it reaches as it grows and shrinks to them.</summary>
[IcicleComponent("orrery.Orrery")]
public partial struct Orrery
{
    public uint Planets = 8;
    public float Reach;
}

/// <summary>What the orrery is put together from.</summary>
[IcicleComponent("orrery.Parts")]
public partial struct Parts
{
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Rod;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Collar;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Rail;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Band;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Gear;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Pinion;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Moon;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Star;
    [IcicleField(AssetKind = "icicle.mesh")] public InlineArray4<AssetHandle> Planets;
    [IcicleField(AssetKind = "icicle.mesh")] public InlineArray2<AssetHandle> Rocks;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle Brass;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle Steel;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle Pearl;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle Gold;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle Glow;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle Dust;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray4<AssetHandle> Stones;
}

/// <summary>Turns its Entity about its own Y axis, itself tilted about X: radians, and radians per second.</summary>
[IcicleComponent("orrery.Turn")]
public partial struct Turn
{
    public float Tilt;
    public float Phase;
    public float Speed;

    public Turn(double tilt = 0.0, double phase = 0.0, double speed = 0.0) => (Tilt, Phase, Speed) = ((float)tilt, (float)phase, (float)speed);
}

/// <summary>The root of one planet's machinery, which everything it carries hangs from.</summary>
[IcicleComponent("orrery.Branch")]
public partial struct Branch
{
    public uint Planet;
}

/// <summary>As wide as the orrery reaches, such as the table it stands on.</summary>
[IcicleComponent("orrery.Spread")]
public partial struct Spread;

/// <summary>Carries a Camera around the orrery, as far off as it takes to see all of it.</summary>
[IcicleComponent("orrery.Orbit")]
public partial struct Orbit
{
    public float Seconds = 150f;
    public float Elevation = 0.5f;
    public float Margin = 1.85f;
}

/// <summary>The times the overlay shows, and the planets that already have a Branch.</summary>
public sealed class Stage(Func<double> now) : IResource<Stage>
{
    public static ResourceDefinition<Stage> Definition { get; } = ResourceDefinition.DefineObject<Stage>("orrery.Stage", state: false);

    public Func<double> Now { get; } = now;
    public double Began = now();
    public double Frame;
    public double Step;
    public double ShownAt;
    public string Shown = string.Empty;
    public readonly HashSet<uint> There = [];
}

public static class Game
{
    private const int Most = 14;

    /// <summary>The Branch that carries the stars.</summary>
    private const uint Sky = 1000u;
    private const double Tau = 2.0 * Math.PI;
    private const double Golden = 2.399963;
    private const double Height = 1.8;
    private static readonly float Sqrt12 = (float)(1.0 / Math.Sqrt(2.0));
    private static readonly double[] PlanetSizes = [0.4, 0.5, 0.56, 0.46, 0.86, 0.72, 0.64, 0.58];
    private static readonly int[] PlanetKinds = [3, 0, 2, 3, 0, 1, 2, 1];
    private static readonly (double Radius, int Count)[] Rings = [(1.45, 40), (1.7, 52)];

    private static double OrbitOf(int planet) => 3.1 + 1.6 * planet;
    private static double SpeedOf(int planet) => 0.9 * SimMath.Pow(OrbitOf(planet) / 3.0, -1.3);
    private static double ReachOf(int planets) => OrbitOf(planets - 1) + 2.0;

    private static Func<double> Randoms(uint seed)
    {
        var state = unchecked((seed + 1u) * 0x9e3779b1u);
        return () => Mulberry32.NextDouble(ref state);
    }

    private static Entity Axis(Commands commands, Entity parent, Turn turn, Vector3 at = default) =>
        commands.Spawn(new Transform(at), new ChildOf(parent), turn);

    private static Entity Part(Commands commands, Entity parent, Transform at, AssetHandle mesh, AssetHandle material) =>
        commands.Spawn(at, new ChildOf(parent), new MeshRenderer { Mesh = mesh, Material = material });

    private static Entity Part(Commands commands, Entity parent, Vector3 at, Vector3 scale, AssetHandle mesh, AssetHandle material) =>
        Part(commands, parent, new Transform(at, Quaternion.Identity, scale), mesh, material);

    /// <summary>A part that turns.</summary>
    private static Entity Wheel(Commands commands, Entity parent, Turn turn, Vector3 at, Vector3 scale, AssetHandle mesh, AssetHandle material) =>
        commands.Spawn(new Transform(at, Quaternion.Identity, scale), new ChildOf(parent), turn, new MeshRenderer { Mesh = mesh, Material = material });

    private static void GrowBranch(Commands commands, Entity root, in Parts parts, int planet)
    {
        var random = Randoms((uint)planet);
        var orbit = OrbitOf(planet);
        var speed = SpeedOf(planet);
        var height = 1.42 - 0.075 * planet;
        Part(commands, root, new Vector3(0f, 0.012f, 0f), new Vector3((float)orbit), parts.Rail, parts.Brass);

        var arm = Axis(commands, root, new Turn(phase: planet * Golden, speed: speed), new Vector3(0f, (float)height, 0f));
        var end = new Vector3((float)orbit, 0f, 0f);
        var wide = 0.44 + 0.04 * planet;
        Part(commands, arm, default, new Vector3(0.2f, 0.035f, 0.2f), parts.Collar, parts.Steel);
        Part(commands, arm, new Vector3(0f, 0.02f, 0f), new Vector3((float)wide, 0.35f, (float)wide), parts.Gear, parts.Brass);
        Part(commands, arm, default, new Vector3((float)(orbit + 0.12), 0.08f, 0.08f), parts.Rod, parts.Brass);
        Part(commands, arm, default, new Vector3(-1.1f, 0.07f, 0.07f), parts.Rod, parts.Brass);
        Part(commands, arm, new Vector3(-1.1f, 0f, 0f), new Vector3(0.16f), parts.Moon, parts.Steel);
        Part(commands, arm, end, new Vector3(0.085f, 0.09f, 0.085f), parts.Collar, parts.Steel);
        Part(commands, arm, end, new Vector3(0.09f), parts.Moon, parts.Brass);

        var around = planet * Golden + 1.0;
        var off = wide * (4.0 / 3.0);
        var shaft = new Vector3((float)(off * SimMath.Cos(around)), (float)(height + 0.02), (float)(-off * SimMath.Sin(around)));
        var pinion = Wheel(commands, root, new Turn(speed: -3.0 * speed), shaft, new Vector3((float)(wide / 3.0), 0.35f, (float)(wide / 3.0)), parts.Pinion, parts.Steel);
        var post = commands.Spawn(new Transform(default, Quaternion.Identity, new Vector3(1f, (float)(1.0 / 0.35), 1f)), new ChildOf(pinion), new Turn());
        Part(commands, post, new Transform(default, new Quaternion(0f, 0f, -Sqrt12, Sqrt12), new Vector3((float)height, 0.12f, 0.12f)), parts.Rod, parts.Steel);

        var stem = Height - height;
        Part(commands, arm, new Transform(end, new Quaternion(0f, 0f, Sqrt12, Sqrt12), new Vector3((float)stem, 0.06f, 0.06f)), parts.Rod, parts.Brass);

        var size = PlanetSizes[planet % 8];
        var carrier = Axis(commands, arm, new Turn(tilt: 0.1 + 0.3 * random(), speed: -speed), new Vector3((float)orbit, (float)stem, 0f));
        Wheel(commands, carrier, new Turn(speed: 0.5 + random()), default, new Vector3((float)size), parts.Planets[PlanetKinds[planet % 8]], AssetHandle.None);

        if (planet % 8 == 4 || planet % 8 == 6)
        {
            for (var i = 0; i < Rings.Length; i++)
            {
                var hoop = Axis(commands, carrier, new Turn(speed: 0.5 - 0.15 * i));
                var radius = size * Rings[i].Radius;
                Part(commands, hoop, default, new Vector3((float)radius, 0.6f, (float)radius), parts.Band, i != 0 ? parts.Pearl : parts.Gold);
                for (var g = 0; g < Rings[i].Count; g++)
                {
                    var a = (g / (double)Rings[i].Count) * Tau;
                    var r = radius * (1.02 + 0.05 * random());
                    var grain = new Vector3((float)(r * SimMath.Cos(a)), 0.02f, (float)(-r * SimMath.Sin(a)));
                    Wheel(commands, hoop, new Turn(phase: a, speed: 1.0 + random()), grain, new Vector3(0.022f), parts.Rocks[g % 2], parts.Dust);
                }
            }
        }

        var moons = 2 + ((planet * 5) % 4);
        for (var m = 0; m < moons; m++)
        {
            var far = new Vector3((float)(size + 0.24 + 0.2 * m), 0f, 0f);
            var swing = Axis(commands, carrier, new Turn(tilt: 0.5 * (random() - 0.5), phase: random() * Tau, speed: 1.6 / (1.0 + 0.6 * m)));
            Part(commands, swing, default, far with { Y = 0.028f, Z = 0.028f }, parts.Rod, parts.Brass);
            var moon = Axis(commands, swing, new Turn(tilt: 0.3, speed: 1.2), far);
            var body = 0.085 + 0.045 * random();
            Wheel(commands, moon, new Turn(speed: 0.7), default, new Vector3((float)body), parts.Moon, m % 2 != 0 ? parts.Pearl : parts.Steel);
            for (var n = 0; n < 6; n++)
            {
                var hand = Axis(commands, moon, new Turn(phase: (n / 6.0) * Tau, speed: 0.9));
                Wheel(commands, hand, new Turn(speed: 3.0), new Vector3((float)(body + 0.07), 0f, 0f), new Vector3(0.03f), parts.Star, parts.Gold);
            }
        }

        var belt = Axis(commands, root, new Turn(phase: planet, speed: 0.35 * speed), new Vector3(0f, 0.3f, 0f));
        var whirls = 9 + planet;
        for (var w = 0; w < whirls; w++)
        {
            var a = ((w + 0.25 * random()) / whirls) * Tau;
            var r = orbit + 0.8;
            var at = new Vector3((float)(r * SimMath.Cos(a)), (float)(0.1 * random()), (float)(-r * SimMath.Sin(a)));
            var way = w % 2 != 0 ? -1.0 : 1.0;
            var whirl = Axis(commands, belt, new Turn(tilt: 0.5 * (random() - 0.5), speed: way * (0.5 + 0.4 * random())), at);
            for (var h = 0; h < 10; h++)
            {
                var hand = Axis(commands, whirl, new Turn(phase: h * Math.PI - way * h * 0.3, speed: way * 0.1));
                var roll = Axis(commands, hand, new Turn(tilt: 0.9, speed: 1.4 + random()), new Vector3((float)(0.1 + 0.056 * h), 0f, 0f));
                for (var k = 0; k < 8; k++)
                {
                    var b = (k / 8.0) * Tau + random();
                    var far = 0.04 + 0.05 * random();
                    var rock = new Vector3((float)(far * SimMath.Cos(b)), (float)(0.06 * (random() - 0.5)), (float)(-far * SimMath.Sin(b)));
                    var big = (float)((0.024 + 0.026 * random()) * (1.3 - 0.06 * h));
                    Wheel(commands, roll, new Turn(random() * Tau, random() * Tau, 2.0 * random()), rock, new Vector3(big), parts.Rocks[k % 2], parts.Stones[planet % 4]);
                }
            }
        }
    }

    private static void GrowSky(Commands commands, Entity root, in Parts parts)
    {
        var random = Randoms(Sky);
        var shell = root;
        for (var i = 0; i < 6; i++)
        {
            shell = Axis(commands, shell, new Turn(tilt: 0.1 * i, speed: 0.004));
            for (var s = 0; s < 120; s++)
            {
                var y = 2.0 * random() - 1.0;
                var a = random() * Tau;
                var r = 90.0 * Math.Sqrt(1.0 - y * y);
                var b = random();
                var bright = b * b * b * b;
                var at = new Vector3((float)(r * SimMath.Cos(a)), (float)(90.0 * y), (float)(r * SimMath.Sin(a)));
                Part(commands, shell, at, new Vector3((float)(0.16 + 0.22 * bright)), parts.Star, s % 5 != 0 ? parts.Pearl : parts.Glow);
            }
        }
    }

    private static readonly SystemDefinition KeysSystem = SystemDefinition.Define(
        "orrery.keys",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        run: static (InputFrameStore input, Stage stage, Query<Mut<Orrery>> orreries) =>
        {
            var now = stage.Now();
            stage.Frame += (now - stage.Began - stage.Frame) * 0.1;
            stage.Began = now;
            var change = 0;
            for (var i = 0; i < input.Events.Count; i++)
            {
                if (input.IsConsumed(i) || input.Events[i] is not KeyInputEvent { Phase: KeyPhase.Down } key) continue;
                if (key.Code is "ArrowUp" or "Equal" or "NumpadAdd") change++;
                if (key.Code is "ArrowDown" or "Minus" or "NumpadSubtract") change--;
            }
            if (change == 0) return;
            foreach (Mut<Orrery> orrery in orreries)
                orrery.Value = orrery.Value with { Planets = (uint)Math.Clamp((int)orrery.Value.Planets + change, 1, Most) };
        });

    private static readonly SystemDefinition GrowSystem = SystemDefinition.Define(
        "orrery.grow",
        on: CoreSchedules.First,
        after: ["orrery.keys"],
        edit: EditPolicy.Skip,
        pinned: true,
        run: static (Stage stage, Commands commands, Query<Orrery, Parts> orreries, Query<Branch> branches) =>
        {
            foreach (var (entity, orrery, parts) in orreries)
            {
                stage.There.Clear();
                foreach (var (root, branch) in branches)
                {
                    if (branch.Planet < orrery.Planets || branch.Planet == Sky) stage.There.Add(branch.Planet);
                    else commands.Despawn(root);
                }

                Entity Root(uint planet) => commands.Spawn(new Branch { Planet = planet }, new Transform(), new ChildOf(entity));
                if (!stage.There.Contains(Sky)) GrowSky(commands, Root(Sky), parts);
                for (uint planet = 0; planet < orrery.Planets; planet++)
                {
                    if (!stage.There.Contains(planet)) GrowBranch(commands, Root(planet), parts, (int)planet);
                }
            }
        });

    private static readonly SystemDefinition TurnSystem = SystemDefinition.Define(
        "orrery.turn",
        on: CoreSchedules.Update,
        parallel: true,
        slicePartitions: 8,
        run: static (TimeData time, Query<Turn, Mut<Transform>> nodes) =>
        {
            double elapsed = time.Elapsed;
            foreach (var (turn, at) in nodes)
            {
                var half = (turn.Phase + turn.Speed * elapsed) * 0.5;
                var (sin, cos) = (SimMath.Sin(half), SimMath.Cos(half));
                var (sinTilt, cosTilt) = (SimMath.Sin(turn.Tilt * 0.5), SimMath.Cos(turn.Tilt * 0.5));
                at.Value = at.Value with { Rotation = new Quaternion((float)(sinTilt * cos), (float)(cosTilt * sin), (float)(sinTilt * sin), (float)(cosTilt * cos)) };
            }
        });

    private static readonly SystemDefinition FrameSystem = SystemDefinition.Define(
        "orrery.frame",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<Mut<Orrery>> orreries, Query<Mut<Transform>, With<Spread>, Without<Orbit>> tables, Query<Orbit, Mut<Transform>> cameras) =>
        {
            foreach (Mut<Orrery> orrery in orreries)
            {
                var to = ReachOf((int)orrery.Value.Planets);
                var reach = orrery.Value.Reach == 0f ? (float)to : (float)(to + (orrery.Value.Reach - to) * SimMath.Exp(-2.5 * (double)time.Dt));
                orrery.Value = orrery.Value with { Reach = reach };
                foreach (var (at, _, _) in tables) at.Value = at.Value with { Scale = new Vector3(reach) };

                var wide = Math.Max(reach, 9.0);
                foreach (var (orbit, at) in cameras)
                {
                    var turn = 0.4 + ((double)time.Elapsed / orbit.Seconds) * Tau;
                    var distance = wide * orbit.Margin;
                    var flat = distance * SimMath.Cos(orbit.Elevation);
                    at.Value = at.Value with
                    {
                        Translation = new Vector3(
                            (float)(flat * SimMath.Sin(turn)),
                            (float)(distance * SimMath.Sin(orbit.Elevation) - 0.11 * wide),
                            (float)(flat * SimMath.Cos(turn))),
                        Rotation = SimMath.AxisAngle(Vector3.UnitY, (float)turn) * SimMath.AxisAngle(Vector3.UnitX, -orbit.Elevation),
                    };
                }
            }
        });

    private static readonly SystemDefinition OverlaySystem = SystemDefinition.Define(
        "orrery.overlay",
        on: CoreSchedules.Update,
        run: static (TimeData time, Stage stage, ScreenPrinter screen, Query<Orrery> orreries, Query<With<Turn>> nodes) =>
        {
            if (stage.Shown.Length == 0 || time.Elapsed >= stage.ShownAt + 0.25)
            {
                stage.ShownAt = time.Elapsed;
                var fps = stage.Frame > 0.0 ? (int)Math.Round(1000.0 / stage.Frame, MidpointRounding.AwayFromZero) : 0;
                stage.Shown = string.Create(CultureInfo.InvariantCulture, $"Frame {stage.Frame:F1} ms ({fps} fps), step {stage.Step:F1} ms");
            }
            void Show(string key, string text) => screen.Print(text, key: key, seconds: 0);
            var turning = 0;
            foreach (var _ in nodes) turning++;
            foreach (Orrery orrery in orreries)
                Show("orrery.count", string.Create(CultureInfo.InvariantCulture, $"{orrery.Planets} {(orrery.Planets == 1 ? "planet" : "planets")}, {turning:N0} nodes"));
            Show("orrery.times", stage.Shown);
            Show("orrery.keys", "Up and Down add and remove a planet");
        });

    /// <summary>A brass orrery: planets, moons, moonlets and rocks on axes that turn on axes that turn.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "orrery",
        register:
        [
            Orrery.Definition, Parts.Definition, Turn.Definition, Branch.Definition, Spread.Definition, Orbit.Definition, Stage.Definition,
            KeysSystem, GrowSystem, TurnSystem, FrameSystem, OverlaySystem,
        ],
        startSync: static (ctx, _) =>
        {
            var stage = new Stage(() => ctx.Host.Now() ?? 0.0);
            ctx.World.SetResource(stage);
            ctx.OnStep(() => stage.Step += (stage.Now() - stage.Began - stage.Step) * 0.1);
            ctx.World.SetResource(new Lighting(
                    [0.55f, 0.75f, 0.4f],
                    [3.6f, 3.2f, 2.7f],
                    [0.3f, 0.36f, 0.55f],
                    [0.16f, 0.11f, 0.07f]));
        });
}
