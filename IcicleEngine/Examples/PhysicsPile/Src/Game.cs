using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Render;

/// <summary>How many blocks stand on the table, and what they and the balls look like.</summary>
[IcicleComponent("pile.Pile")]
public partial struct Pile
{
    [IcicleField(Min = 0, Max = 2000)] public uint Count = 1000;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Cube;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Plank;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Ball;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle BallMaterial;
    [IcicleField(AssetKind = AudioAssets.AssetKindId)] public AssetHandle ImpactSound;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray6<AssetHandle> Materials;
}

/// <summary>Marks a block of the pile.</summary>
[IcicleComponent("pile.Block")]
public partial struct Block;

/// <summary>A launched ball; the one with the lowest number is the oldest.</summary>
[IcicleComponent("pile.Ball")]
public partial struct Ball
{
    public uint Serial;
}

/// <summary>Asks for a ball launched from a point in a direction.</summary>
[IcicleMessage("pile.Launch")]
public partial struct Launch
{
    public Vector3 From;
    public Vector3 Direction;
}

/// <summary>Asks for the pile as it was at first.</summary>
[IcicleMessage("pile.Reset")]
public partial struct Reset;

/// <summary>How many blocks the pile was built with, and how many balls were launched since.</summary>
[IcicleResource("pile.Built")]
public partial struct Built
{
    public uint Count;
    public uint Launched;
}

/// <summary>How long a frame and a Step take, smoothed, in milliseconds.</summary>
public sealed class Meter(Func<double?> now) : IResource<Meter>
{
    public static ResourceDefinition<Meter> Definition { get; } = ResourceDefinition.DefineObject<Meter>("pile.Console", state: false);

    private double? _began;
    private double? _last;

    public double Frame { get; private set; }
    public double Step { get; private set; }

    public void BeginStep()
    {
        if (now() is not { } began) return;
        if (_last is { } last) Frame = Smooth(Frame, began - last);
        _last = _began = began;
    }

    public void EndStep()
    {
        if (_began is not { } began) return;
        Step = Smooth(Step, (now() ?? began) - began);
        _began = null;
    }

    private static double Smooth(double shown, double ms) => shown == 0.0 ? ms : shown + (ms - shown) * 0.05;
}

/// <summary>When an impact was last heard, of any block and of each.</summary>
public sealed class ImpactTimes : IResource<ImpactTimes>
{
    public static ResourceDefinition<ImpactTimes> Definition { get; } = ResourceDefinition.DefineObject<ImpactTimes>("pile.CollisionAudio", state: false);

    public double Last = -1.0;
    public readonly Dictionary<Entity, double> Of = [];
}

public static class Game
{
    private const double CubeSize = 0.5;
    private const double PlankX = 1.5;
    private const double PlankY = 0.3;
    private const double PlankZ = 0.5;
    private const double Gap = 0.004;
    private const int MaxBalls = 20;
    private const double LaunchSpeed = 32.0;
    private const float MinImpactSpeed = 2f;
    private const double ImpactPause = 0.05;
    private const double ImpactPauseOfOne = 0.12;

    private static readonly uint[] Counts = [100, 250, 500, 1000, 1500, 2000];

    private readonly record struct Placed(bool IsPlank, double X, double Y, double Z, double Turn, int Color);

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
                    SimMath.Cos(angle) * radius,
                    (layer + 0.5) * CubeSize,
                    SimMath.Sin(angle) * radius,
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
        return (SimMath.Cos(angle) * ring * 4.2, SimMath.Sin(angle) * ring * 4.2);
    }

    private static IEnumerable<Placed> Layout(int count)
    {
        for (var i = 0; count > 0; i++)
        {
            var (x, z) = Plot(i);
            var blocks = i == 0 ? Turret(18, 14) : (i % 4) switch
            {
                1 => Stack(15),
                2 => Pyramid(6),
                3 => Turret(10, 9),
                _ => Wall(10),
            };
            var turn = i > 0 && i % 4 == 0 ? SimMath.Atan2(x, z) : 0.0;
            var (sin, cos) = (SimMath.Sin(turn), SimMath.Cos(turn));
            foreach (var b in blocks)
            {
                if (count-- <= 0) yield break;
                yield return b with { X = x + b.X * cos + b.Z * sin, Z = z + b.Z * cos - b.X * sin, Turn = b.Turn + turn, Color = b.Color + i };
            }
        }
    }

    private static readonly SystemDefinition InputSystem = SystemDefinition.Define(
        "pile.input",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        run: static (InputFrameStore input, Meter meter, ResOpt<RenderViews> views, MessageWriter<Launch> launches, MessageWriter<Reset> resets, Query<Mut<Pile>> piles) =>
        {
            meter.BeginStep();
            for (var i = 0; i < input.Events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                if (input.Events[i] is KeyInputEvent { Phase: KeyPhase.Down, Repeat: false } key)
                {
                    if (key.Code == "KeyR") resets.Write(new Reset());
                    foreach (Mut<Pile> pile in piles)
                    {
                        var count = pile.Value.Count;
                        if (key.Code == "ArrowUp") pile.Value = pile.Value with { Count = Counts.FirstOrDefault(more => more > count, count) };
                        if (key.Code == "ArrowDown") pile.Value = pile.Value with { Count = Counts.LastOrDefault(less => less < count, count) };
                    }
                }
                else if (input.Events[i] is PointerInputEvent { Phase: PointerPhase.Down, Button: 0 } click &&
                    views.Value?.Views.FirstOrDefault(shown => shown.Window == click.Window) is { } view)
                {
                    var (x, y, width, height) = view.Viewport;
                    var t = view.Transform;
                    var right = (((click.X - x) / width) * 2.0 - 1.0) / view.Projection[0];
                    var up = (1.0 - ((click.Y - y) / height) * 2.0) / view.Projection[5];
                    float Along(int row) => (float)(t[row] * right + t[row + 1] * up - t[row + 2]);
                    launches.Write(new Launch { From = new Vector3(t[3], t[7], t[11]), Direction = new Vector3(Along(0), Along(4), Along(8)) });
                }
            }
        });

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "pile.build",
        on: CoreSchedules.Update,
        run: static (MessageReader<Reset> resets, ResMut<Built> built, Commands commands, Query<Pile> piles, Query<Block> blocks, Query<Ball> balls) =>
        {
            var reset = resets.Any();
            foreach (Pile pile in piles)
            {
                if (pile.Count == built.Value.Count && !reset) continue;
                built.Value = new Built { Count = pile.Count };
                foreach (var (entity, _) in blocks) commands.Despawn(entity);
                foreach (var (entity, _) in balls) commands.Despawn(entity);
                foreach (var b in Layout((int)pile.Count))
                {
                    commands.Spawn(
                        new Transform(new Vector3((float)b.X, (float)b.Y, (float)b.Z), SimMath.AxisAngle(Vector3.UnitY, (float)b.Turn)),
                        new MeshRenderer { Mesh = b.IsPlank ? pile.Plank : pile.Cube, Material = pile.Materials[b.Color % 6] },
                        new RigidBody { Kind = RigidBodyKind.Dynamic },
                        new Collider
                        {
                            HalfExtents = b.IsPlank ? new Vector3((float)(PlankX / 2.0), (float)(PlankY / 2.0), (float)(PlankZ / 2.0)) : new Vector3((float)(CubeSize / 2.0)),
                            Friction = 0.55f,
                            Density = 500f,
                        },
                        new Block());
                }
            }
        });

    private static readonly SystemDefinition LaunchSystem = SystemDefinition.Define(
        "pile.launch",
        on: CoreSchedules.Update,
        after: ["pile.build"],
        run: static (MessageReader<Launch> launches, ResMut<Built> built, Commands commands, Query<Pile> piles, Query<Ball> balls) =>
        {
            var asked = new List<Launch>();
            foreach (var launch in launches) asked.Add(launch);
            if (asked.Count == 0) return;
            asked.RemoveRange(0, Math.Max(0, asked.Count - MaxBalls));

            var flying = new List<(uint Serial, Entity Entity)>();
            foreach (var (entity, ball) in balls) flying.Add((ball.Serial, entity));
            flying.Sort(static (a, b) => a.Serial.CompareTo(b.Serial));
            for (var i = 0; i < flying.Count + asked.Count - MaxBalls; i++) commands.Despawn(flying[i].Entity);

            foreach (Pile pile in piles)
            {
                foreach (var launch in asked)
                {
                    var way = launch.Direction;
                    var length = Math.Sqrt((double)way.X * way.X + (double)way.Y * way.Y + (double)way.Z * way.Z);
                    if (length == 0.0) length = 1.0;
                    commands.Spawn(
                        new Transform(launch.From),
                        new MeshRenderer { Mesh = pile.Ball, Material = pile.BallMaterial },
                        new RigidBody { Kind = RigidBodyKind.Dynamic },
                        new Collider { Shape = ColliderShapeKind.Sphere, Radius = 0.5f, Density = 2400f, Friction = 0.5f, Flags = ColliderFlags.Events },
                        new Velocity { Linear = new Vector3((float)(way.X / length * LaunchSpeed), (float)(way.Y / length * LaunchSpeed), (float)(way.Z / length * LaunchSpeed)) },
                        new Ball { Serial = built.Value.Launched });
                    built.Value = built.Value with { Launched = built.Value.Launched + 1 };
                }
            }
        });

    private static readonly SystemDefinition FallSystem = SystemDefinition.Define(
        "pile.fall",
        on: CoreSchedules.Update,
        run: static (Commands commands, Query<RigidBody, Transform> bodies) =>
        {
            foreach (var (entity, body, at) in bodies)
            {
                if (body.Kind == RigidBodyKind.Dynamic && at.Translation.Y < -25f) commands.Despawn(entity);
            }
        });

    /// <summary>Plays the hardest impact of a Step, unless one was heard a moment ago.</summary>
    private static readonly SystemDefinition CollisionAudioSystem = SystemDefinition.Define(
        "pile.collisionAudio",
        on: CoreSchedules.PostUpdate,
        before: [AudioPlugin.StepSystemId],
        edit: EditPolicy.Skip,
        pinned: true,
        run: static (
            MessageReader<CollisionStarted> collisions, MessageReader<Reset> resets, TimeData time,
            MessageWriter<PlaySound> sounds, AssetStore assets, ImpactTimes heard, Query<Pile> piles, Query<Velocity> velocities) =>
        {
            if (resets.Any())
            {
                heard.Last = -1.0;
                heard.Of.Clear();
            }
            var sound = AssetHandle.None;
            foreach (Pile pile in piles)
            {
                if (sound.IsNone) sound = pile.ImpactSound;
            }

            double elapsed = time.Elapsed;
            bool Resting(Entity entity) => heard.Of.TryGetValue(entity, out var last) && elapsed - last < ImpactPauseOfOne;
            Vector3 VelocityOf(Entity entity) => velocities.TryGet(entity, out var velocity) ? velocity.Linear : Vector3.Zero;

            // All are read even when none is played, so that the next Step does not hear them late.
            var quiet = sound.IsNone || elapsed - heard.Last < ImpactPause;
            var hardest = 0f;
            var (first, second) = (Entity.None, Entity.None);
            foreach (var hit in collisions)
            {
                if (quiet || Resting(hit.A) || Resting(hit.B)) continue;
                var speed = Vector3.Distance(VelocityOf(hit.A), VelocityOf(hit.B));
                if (speed > hardest) (hardest, first, second) = (speed, hit.A, hit.B);
            }
            if (hardest < MinImpactSpeed || assets.GetData<AudioClip>(sound) is null) return;

            var gain = Math.Clamp((hardest - MinImpactSpeed) / 14f, 0.15f, 1f);
            var pitch = 0.88f + ((first.Raw % 7u) * 0.04f);
            sounds.Write(new PlaySound(sound) { Gain = gain, Pitch = pitch });
            heard.Last = heard.Of[first] = heard.Of[second] = elapsed;
        });

    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "pile.hud",
        on: CoreSchedules.PostUpdate,
        edit: EditPolicy.Skip,
        run: static (Meter meter, ScreenPrinter screen, Query<Block> blocks) =>
        {
            var count = 0;
            foreach (var _ in blocks) count++;
            var times = meter.Frame > 0.0
                ? string.Create(CultureInfo.InvariantCulture, $" | frame {meter.Frame:F1} ms | step {meter.Step:F1} ms")
                : string.Empty;
            screen.Print($"{count} blocks{times}", key: "pile.count", seconds: 0);
            screen.Print("Click: launch a ball | R: reset | Up/Down: how many", key: "pile.keys", seconds: 0, color: new ScreenColor(1f, 0.86f, 0.66f));
        });

    /// <summary>
    /// The physics pile: towers, turrets, pyramids and walls of rigid blocks to knock down with balls.
    /// The same clicks at the same Steps always end in the same pile.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "pile",
        register:
        [
            Pile.Definition, Block.Definition, Ball.Definition, Launch.Definition, Reset.Definition, Built.Definition, Meter.Definition, ImpactTimes.Definition,
            InputSystem, BuildSystem, LaunchSystem, FallSystem, CollisionAudioSystem, HudSystem,
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.SetResource(new Lighting(
                    [0.5f, 1f, 0.55f],
                    [3f, 2.75f, 2.4f],
                    [0.5f, 0.56f, 0.66f],
                    [0.3f, 0.25f, 0.2f]));
            var meter = new Meter(() => ctx.Host.Now());
            ctx.World.SetResource(meter);
            ctx.World.SetResource(new ImpactTimes());
            ctx.OnStep(meter.EndStep);
        });
}
