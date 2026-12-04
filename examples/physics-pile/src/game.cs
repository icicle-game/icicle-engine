using System;
using System.Collections.Generic;
using System.Globalization;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Bepu;
using Icicle.Render.Extract;
using Icicle.Types;

public static class Game
{
    private const int Colors = 6;
    private const double CubeSize = 0.5;
    private const double PlankX = 1.5;
    private const double PlankY = 0.3;
    private const double PlankZ = 0.5;
    private const double Gap = 0.004;
    private const int MaxBalls = 20;
    private const double LaunchSpeed = 32.0;

    private static readonly uint[] Counts = [100u, 250u, 500u, 1000u, 1500u, 2000u];

    /// <summary>How many blocks stand on the table, and what they and the balls look like.</summary>
    public static ComponentDefinition Pile { get; } = ComponentDefinition.Define(
        "pile.Pile",
        ComponentSchema.Create(
            ("count", FieldSchema.U32.Default(1000u).Bounds(min: 0, max: 2000)),
            ("cube", FieldSchema.AssetRef("icicle.mesh")),
            ("plank", FieldSchema.AssetRef("icicle.mesh")),
            ("ball", FieldSchema.AssetRef("icicle.mesh")),
            ("ballMaterial", FieldSchema.AssetRef("icicle.material")),
            ("materials", FieldSchema.Array(FieldSchema.AssetRef("icicle.material"), Colors))));

    /// <summary>Marks a block of the pile.</summary>
    public static ComponentDefinition Block { get; } = ComponentDefinition.DefineTag("pile.Block");

    /// <summary>A launched ball; the one with the lowest number is the oldest.</summary>
    public static ComponentDefinition Ball { get; } = ComponentDefinition.Define(
        "pile.Ball",
        ComponentSchema.Create(("serial", FieldSchema.U32)));

    /// <summary>Asks for a ball launched from a point in a direction.</summary>
    public static MessageDefinition Launch { get; } = MessageDefinition.Define(
        "pile.Launch",
        ComponentSchema.Create(
            ("from", FieldSchema.Vec3f),
            ("direction", FieldSchema.Vec3f)));

    /// <summary>Asks for the pile as it was at first.</summary>
    public static MessageDefinition Reset { get; } = MessageDefinition.Define(
        "pile.Reset",
        ComponentSchema.Empty);

    /// <summary>How many blocks the pile was built with, and how many balls were launched since.</summary>
    public static ResourceDefinition Built { get; } = ResourceDefinition.Define(
        "pile.Built",
        ComponentSchema.Create(
            ("count", FieldSchema.U32),
            ("launched", FieldSchema.U32)));

    private sealed class ConsoleState
    {
        public required IHostInput? Input { get; init; }
        public required Func<RenderViews?> Views { get; init; }
        public required Func<double?> Now { get; init; }
        public double? Began;
        public double? Last;
        public double FrameMs;
        public double StepMs;
    }

    private static readonly ResourceDefinition ConsoleRes =
        ResourceDefinition.DefineObject<ConsoleState>("pile.Console", state: false);

    private readonly record struct Placed(bool IsPlank, double X, double Y, double Z, double Turn, int Color);

    private static double Smooth(double shown, double ms) => shown == 0.0 ? ms : shown + (ms - shown) * 0.05;

    private static uint[] ToUIntArray(object raw)
    {
        if (raw is uint[] ua) return ua;
        var oa = (object[])raw;
        var res = new uint[oa.Length];
        for (var i = 0; i < oa.Length; i++) res[i] = Convert.ToUInt32(oa[i], CultureInfo.InvariantCulture);
        return res;
    }

    private static IEnumerable<Placed> Stack(int layers)
    {
        for (var layer = 0; layer < layers; layer++)
        {
            for (var i = -1; i <= 1; i++)
            {
                var aside = i * (PlankZ + Gap);
                var y = (layer + 0.5) * PlankY;
                var across = layer % 2 == 1;
                yield return new Placed(
                    true,
                    across ? aside : 0.0,
                    y,
                    across ? 0.0 : aside,
                    across ? Math.PI / 2.0 : 0.0,
                    layer / 3);
            }
        }
    }

    private static IEnumerable<Placed> Pyramid(int side)
    {
        for (var layer = 0; layer < side; layer++)
        {
            var n = side - layer;
            for (var k = 0; k < n * n; k++)
            {
                var x = ((k % n) - (n - 1) / 2.0) * (CubeSize + Gap);
                var z = ((k / n) - (n - 1) / 2.0) * (CubeSize + Gap);
                yield return new Placed(false, x, (layer + 0.5) * CubeSize, z, 0.0, layer);
            }
        }
    }

    private static IEnumerable<Placed> Turret(int around, int layers)
    {
        var radius = (around * CubeSize * 1.12) / (Math.PI * 2.0);
        for (var layer = 0; layer < layers; layer++)
        {
            for (var i = 0; i < around; i++)
            {
                var angle = ((i + (layer % 2) / 2.0) / around) * Math.PI * 2.0;
                yield return new Placed(
                    false,
                    Math.Cos(angle) * radius,
                    (layer + 0.5) * CubeSize,
                    Math.Sin(angle) * radius,
                    -angle,
                    layer / 2);
            }
        }
    }

    private static IEnumerable<Placed> Wall(int width)
    {
        for (var course = 0; course < width; course++)
        {
            var n = width - course;
            for (var i = 0; i < n; i++)
            {
                var x = (i - (n - 1) / 2.0) * (CubeSize + Gap);
                yield return new Placed(false, x, (course + 0.5) * CubeSize, 0.0, 0.0, course);
            }
        }
    }

    private static (double X, double Z) Plot(int i)
    {
        if (i == 0) return (0.0, 0.0);
        int first = 1, ring = 1;
        for (; i >= first + ring * 6; ring++) first += ring * 6;
        var place = ((i - first) * 5) % (ring * 6);
        var angle = (place / (double)(ring * 6)) * Math.PI * 2.0 + ring * 0.5;
        return (Math.Cos(angle) * ring * 4.2, Math.Sin(angle) * ring * 4.2);
    }

    private static IEnumerable<Placed> Layout(int count)
    {
        var left = count;
        for (var i = 0; left > 0; i++)
        {
            var (x, z) = Plot(i);
            var kind = i % 4;
            var blocks = i == 0
                ? Turret(18, 14)
                : kind == 1
                    ? Stack(15)
                    : kind == 2
                        ? Pyramid(6)
                        : kind == 3
                            ? Turret(10, 9)
                            : Wall(10);
            var turn = i == 0 || kind != 0 ? 0.0 : Math.Atan2(x, z);
            var c = Math.Cos(turn);
            var s = Math.Sin(turn);
            foreach (var b in blocks)
            {
                if (left-- <= 0) yield break;
                yield return new Placed(
                    b.IsPlank,
                    x + b.X * c + b.Z * s,
                    b.Y,
                    z + b.Z * c - b.X * s,
                    b.Turn + turn,
                    b.Color + i);
            }
        }
    }

    private static readonly SystemDefinition InputSystem = SystemDefinition.Define(
        "pile.input",
        on: CoreSchedules.First,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["console"] = SystemParam.Res(ConsoleRes),
            ["piles"] = SystemParam.Query([QueryTerm.Write(Pile)]),
            ["launch"] = SystemParam.WriteMessages(Launch),
            ["reset"] = SystemParam.WriteMessages(Reset),
        },
        run: static ctx =>
        {
            var console = ctx.Resource<ConsoleState>("console");
            var now = console.Now();
            if (now.HasValue)
            {
                if (console.Last.HasValue)
                {
                    console.FrameMs = Smooth(console.FrameMs, now.Value - console.Last.Value);
                }
                console.Last = console.Began = now.Value;
            }
            var events = console.Input?.Drain();
            if (events is null) return;
            var piles = ctx.Query("piles");
            var launchWriter = ctx.MessagesWriter("launch");
            var resetWriter = ctx.MessagesWriter("reset");

            for (var i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev is KeyInputEvent { Phase: KeyPhase.Down, Repeat: false } ke)
                {
                    if (ke.Code == "KeyR")
                    {
                        resetWriter.Write();
                        continue;
                    }
                    var way = ke.Code == "ArrowUp" ? 1 : ke.Code == "ArrowDown" ? -1 : 0;
                    if (way == 0) continue;
                    piles.ForEach((_, row) =>
                    {
                        var cur = row.GetField<uint>(Pile, "count");
                        uint next = cur;
                        if (way > 0)
                        {
                            for (var k = 0; k < Counts.Length; k++)
                            {
                                if (Counts[k] > cur) { next = Counts[k]; break; }
                            }
                        }
                        else
                        {
                            for (var k = Counts.Length - 1; k >= 0; k--)
                            {
                                if (Counts[k] < cur) { next = Counts[k]; break; }
                            }
                        }
                        row.SetField(Pile, "count", next);
                    });
                }
                else if (ev is PointerInputEvent { Phase: PointerPhase.Down, Button: 0 } pe)
                {
                    var rv = console.Views();
                    if (rv is null) continue;
                    CameraView? view = null;
                    for (var v = 0; v < rv.Views.Count; v++)
                    {
                        if (rv.Views[v].Window == pe.Window) { view = rv.Views[v]; break; }
                    }
                    if (view is null) continue;
                    var (vx, vy, vw, vh) = view.Viewport;
                    var p = view.Projection;
                    var t = view.Transform;
                    var right = (((pe.X - vx) / vw) * 2.0 - 1.0) / p[0];
                    var up = (1.0 - ((pe.Y - vy) / vh) * 2.0) / p[5];
                    float Along(int row) => (float)(t[row] * right + t[row + 1] * up - t[row + 2]);
                    launchWriter.Write(
                        ("from", new float[] { t[3], t[7], t[11] }),
                        ("direction", new float[] { Along(0), Along(4), Along(8) }));
                }
            }
        });

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "pile.build",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["resets"] = SystemParam.ReadMessages(Reset),
            ["built"] = SystemParam.ResMut(Built),
            ["piles"] = SystemParam.Query([QueryTerm.Read(Pile)]),
            ["blocks"] = SystemParam.Query([], new QueryFilter(With: [Block])),
            ["balls"] = SystemParam.Query([], new QueryFilter(With: [Ball])),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var reset = false;
            foreach (var _ in ctx.MessagesReader("resets").Read()) reset = true;
            var blocks = ctx.Query("blocks");
            var balls = ctx.Query("balls");
            var cmd = ctx.Commands;
            var cubeHalf = new float[] { (float)(CubeSize / 2.0), (float)(CubeSize / 2.0), (float)(CubeSize / 2.0) };
            var plankHalf = new float[] { (float)(PlankX / 2.0), (float)(PlankY / 2.0), (float)(PlankZ / 2.0) };

            ctx.Query("piles").ForEach((_, prow) =>
            {
                var count = prow.GetField<uint>(Pile, "count");
                var builtWords = ctx.ResourceWords("built");
                if (count == builtWords[0] && !reset) return;
                builtWords[0] = count;
                builtWords[1] = 0u;

                blocks.ForEach((e, _) => cmd.Despawn(e));
                balls.ForEach((e, _) => cmd.Despawn(e));

                var cube = prow.GetField<uint>(Pile, "cube");
                var plank = prow.GetField<uint>(Pile, "plank");
                var materials = ToUIntArray(prow.GetField(Pile, "materials"));

                foreach (var b in Layout((int)count))
                {
                    cmd.Spawn(
                        CoreComponents.Transform.Init(
                            ("translation", new float[] { (float)b.X, (float)b.Y, (float)b.Z }),
                            ("rotation", new float[] { 0f, (float)Math.Sin(b.Turn / 2.0), 0f, (float)Math.Cos(b.Turn / 2.0) })),
                        MeshRendererComponents.MeshRenderer.Init(
                            ("mesh", b.IsPlank ? plank : cube),
                            ("material", materials[b.Color % Colors])),
                        PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                        PhysicsComponents.Collider.Init(
                            ("halfExtents", b.IsPlank ? plankHalf : cubeHalf),
                            ("friction", 0.55f),
                            ("density", 500f)),
                        Block.Init());
                }
            });
        });

    private static readonly SystemDefinition LaunchSystem = SystemDefinition.Define(
        "pile.launch",
        on: CoreSchedules.Update,
        after: ["pile.build"],
        paramsMap: new()
        {
            ["launches"] = SystemParam.ReadMessages(Launch),
            ["built"] = SystemParam.ResMut(Built),
            ["piles"] = SystemParam.Query([QueryTerm.Read(Pile)]),
            ["balls"] = SystemParam.Query([QueryTerm.Read(Ball)]),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var allAsked = new List<(float[] From, float[] Direction)>();
            foreach (var msg in ctx.MessagesReader("launches").Read())
            {
                allAsked.Add(((float[])msg["from"]!, (float[])msg["direction"]!));
            }
            if (allAsked.Count == 0) return;

            var startIdx = Math.Max(0, allAsked.Count - MaxBalls);
            var askedCount = allAsked.Count - startIdx;
            var flying = new List<(Entity Entity, uint Serial)>();
            ctx.Query("balls").ForEach((e, row) => flying.Add((e, row.GetField<uint>(Ball, "serial"))));
            flying.Sort(static (a, b) => a.Serial.CompareTo(b.Serial));

            var cmd = ctx.Commands;
            var drop = Math.Max(0, flying.Count + askedCount - MaxBalls);
            for (var i = 0; i < drop; i++) cmd.Despawn(flying[i].Entity);

            ctx.Query("piles").ForEach((_, prow) =>
            {
                var ball = prow.GetField<uint>(Pile, "ball");
                var ballMat = prow.GetField<uint>(Pile, "ballMaterial");
                var builtWords = ctx.ResourceWords("built");
                for (var i = startIdx; i < allAsked.Count; i++)
                {
                    var (from, dir) = allAsked[i];
                    var length = Math.Sqrt((double)dir[0] * dir[0] + (double)dir[1] * dir[1] + (double)dir[2] * dir[2]);
                    if (length == 0.0) length = 1.0;
                    var linear = new float[]
                    {
                        (float)(dir[0] / length * LaunchSpeed),
                        (float)(dir[1] / length * LaunchSpeed),
                        (float)(dir[2] / length * LaunchSpeed),
                    };
                    var serial = builtWords[1]++;
                    cmd.Spawn(
                        CoreComponents.Transform.Init(("translation", new float[] { from[0], from[1], from[2] })),
                        MeshRendererComponents.MeshRenderer.Init(("mesh", ball), ("material", ballMat)),
                        PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                        PhysicsComponents.Collider.Init(
                            ("shape", "sphere"),
                            ("radius", 0.5f),
                            ("density", 2400f),
                            ("friction", 0.5f)),
                        PhysicsComponents.Velocity.Init(("linear", linear)),
                        Ball.Init(("serial", serial)));
                }
            });
        });

    private static readonly SystemDefinition FallSystem = SystemDefinition.Define(
        "pile.fall",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["bodies"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody), QueryTerm.Read(CoreComponents.Transform)]),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var cmd = ctx.Commands;
            ctx.Query("bodies").ForEach((e, row) =>
            {
                if (row.GetField<string>(PhysicsComponents.RigidBody, "kind") == "dynamic" &&
                    row.GetField<float[]>(CoreComponents.Transform, "translation")[1] < -25f)
                {
                    cmd.Despawn(e);
                }
            });
        });

    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "pile.hud",
        on: CoreSchedules.PostUpdate,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["console"] = SystemParam.Res(ConsoleRes),
            ["blocks"] = SystemParam.Query([], new QueryFilter(With: [Block])),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var console = ctx.Resource<ConsoleState>("console");
            var count = 0;
            ctx.Query("blocks").ForEachChunk((_, from, to) => count += to - from);
            var times = console.FrameMs > 0.0
                ? string.Create(CultureInfo.InvariantCulture, $" | frame {console.FrameMs:F1} ms | step {console.StepMs:F1} ms")
                : string.Empty;
            ctx.Screen.Print($"{count} blocks{times}", new ScreenPrintOptions
            {
                Key = "pile.count",
                Duration = Optional<double?>.Some(0.0),
            });
            ctx.Screen.Print("Click: launch a ball | R: reset | Up/Down: how many", new ScreenPrintOptions
            {
                Key = "pile.keys",
                Duration = Optional<double?>.Some(0.0),
                Color = new ScreenColor(1f, 0.86f, 0.66f),
            });
        });

    /// <summary>
    /// The physics pile: towers, turrets, pyramids and walls of rigid blocks to knock down with balls.
    /// The same clicks at the same Steps always end in the same pile.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "pile",
        requires: [RenderPlugins.Default, PhysicsPlugin.Instance, BepuPhysicsPlugin.Instance],
        register:
        [
            Pile, Block, Ball, Launch, Reset, Built, ConsoleRes,
            InputSystem, BuildSystem, LaunchSystem, FallSystem, HudSystem,
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.5f, 1f, 0.55f],
                    [3f, 2.75f, 2.4f],
                    [0.5f, 0.56f, 0.66f],
                    [0.3f, 0.25f, 0.2f]));
            var console = new ConsoleState
            {
                Input = ctx.Host.Input,
                Views = () => ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource),
                Now = () => ctx.Host.Now(),
            };
            ctx.World.InsertObjectResource(ConsoleRes, console);
            ctx.OnStep(() =>
            {
                if (!console.Began.HasValue) return;
                console.StepMs = Smooth(console.StepMs, (ctx.Host.Now() ?? console.Began.Value) - console.Began.Value);
                console.Began = null;
            });
        });
}
