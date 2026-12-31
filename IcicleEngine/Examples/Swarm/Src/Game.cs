using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Core;
using Icicle.Render;

/// <summary>How many creatures there are, what they look like and the waters they keep to.</summary>
[IcicleComponent("swarm.School")]
public partial struct School
{
    [IcicleField(Min = 0, Max = 50_000)] public uint Count = 10_000;
    [IcicleField(AssetKind = "icicle.texture")] public AssetHandle Texture;
    public Vector2 Reach = new(17f, 9.2f);
}

[IcicleComponent("swarm.Creature")]
public partial struct Creature
{
    public Vector2 Velocity;
    public float Depth;
    public float Stroke;
    public float Fright;
    public uint Species;
    public uint Index;
}

/// <summary>Marks the Entity that shows where the school gathers.</summary>
[IcicleComponent("swarm.Lure")]
public partial struct Lure;

/// <summary>A row of the grid around the origin on which creatures sense one another.</summary>
[IcicleComponent("swarm.Currents")]
public partial struct Currents
{
    public CurrentCells Cells;
}

/// <summary>For each cell of a row how many creatures are there, and the sum of their velocities.</summary>
[InlineArray(Game.RowWords)]
public struct CurrentCells
{
    private float _first;
}

public enum PointerState
{
    None,
    Gather,
    Scatter,
}

/// <summary>What the player wants, in world meters; <c>None</c> lets the lure wander by itself.</summary>
[IcicleResource("swarm.Pointer")]
public partial struct Pointer
{
    public PointerState State;
    public float X;
    public float Y;
}

public enum CallState
{
    Gather,
    Scatter,
}

/// <summary>Where the school goes to, or flees from, this Step.</summary>
[IcicleResource("swarm.Call")]
public partial struct Call
{
    public CallState State;
    public float X;
    public float Y;
}

/// <summary>How long frames and Steps take, for the line on the screen.</summary>
public sealed class Timing(Func<double?> now) : IResource<Timing>
{
    public static ResourceDefinition<Timing> Definition { get; } = ResourceDefinition.DefineObject<Timing>("swarm.Console", state: false);

    private double? _began;
    private double? _last;

    public double FrameMs { get; private set; }
    public double StepMs { get; private set; }

    public void Begin()
    {
        if (now() is not { } time) return;
        if (_last is { } last) FrameMs = Smooth(FrameMs, time - last);
        _last = _began = time;
    }

    public void End()
    {
        if (_began is not { } began) return;
        StepMs = Smooth(StepMs, (now() ?? began) - began);
        _began = null;
    }

    private static double Smooth(double shown, double ms) => shown == 0.0 ? ms : shown + (ms - shown) * 0.05;
}

public static class Game
{
    private const double Cell = 0.8;
    private const int Columns = 48;
    private const int Rows = 28;
    private const int CellWords = 3;
    internal const int RowWords = Columns * CellWords;

    private static readonly uint[] Counts = [1_000u, 2_500u, 5_000u, 10_000u, 20_000u, 30_000u, 50_000u];

    private static readonly Vector3[] Tints =
    [
        new(0.22f, 0.95f, 0.86f),
        new(0.62f, 0.5f, 1.0f),
        new(1.0f, 0.72f, 0.3f),
        new(1.0f, 0.4f, 0.46f),
    ];
    private static readonly Vector3 Frightened = new(1.0f, 0.86f, 0.62f);
    private static readonly Vector3 Deep = new(0.03f, 0.17f, 0.3f);

    private static double ColumnOf(double x) => Math.Min(Columns - 1.001, Math.Max(0.0, x / Cell + Columns / 2.0 - 0.5));
    private static double RowOf(double y) => Math.Min(Rows - 1.001, Math.Max(0.0, y / Cell + Rows / 2.0 - 0.5));

    /// <summary>
    /// The cells of all rows of the grid, one after another as their Chunk holds them, or none before there are any.
    /// In place, because each part of the swarm would copy them, which takes as long as the swimming.
    /// </summary>
    private static Span<float> CellsOf(Query rows)
    {
        ColumnView cells = default;
        rows.ForEachChunk((chunk, _, _) => chunk.TryGetColumn(Currents.Definition, out cells));
        return cells.IsValid ? cells.Floats[..(Rows * RowWords)] : [];
    }

    private static double Trait(uint index, uint salt)
    {
        unchecked
        {
            var t = ((index + 1u) * 0x9e3779b1u) ^ ((salt + 1u) * 0x85ebca6bu);
            t = (t ^ (t >> 15)) * 0x2c1b3c6du;
            t = (t ^ (t >> 12)) * 0x297a2d39u;
            return (t ^ (t >> 15)) / 4294967296.0;
        }
    }

    private static readonly SystemDefinition InputSystem = SystemDefinition.Define(
        "swarm.input",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        run: static (InputFrameStore input, Timing timing, RenderViews views, ResMut<Pointer> pointer, Query<Mut<School>> schools) =>
        {
            timing.Begin();
            for (var i = 0; i < input.Events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                switch (input.Events[i])
                {
                    case KeyInputEvent { Phase: KeyPhase.Down, Code: "ArrowUp" or "ArrowDown" } key:
                        foreach (Mut<School> school in schools)
                        {
                            var count = school.Value.Count;
                            count = key.Code == "ArrowUp" ? Counts.FirstOrDefault(c => c > count, count) : Counts.LastOrDefault(c => c < count, count);
                            school.Value = school.Value with { Count = count };
                        }
                        break;
                    case FocusInputEvent { Focused: false }:
                        pointer.Value = pointer.Value with { State = PointerState.None };
                        break;
                    case PointerInputEvent at when views.Views.FirstOrDefault(v => v.Window == at.Window) is { } view:
                        var (left, top, width, height) = view.Viewport;
                        var (lens, camera) = (view.Projection, view.Transform);
                        pointer.Value = new Pointer
                        {
                            State = at.Buttons != 0 ? PointerState.Scatter : PointerState.Gather,
                            X = (float)((((at.X - left) / width) * 2.0 - 1.0) / lens[0] + camera[3]),
                            Y = (float)((1.0 - ((at.Y - top) / height) * 2.0) / lens[5] + camera[7]),
                        };
                        break;
                }
            }
        });

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "swarm.populate",
        on: CoreSchedules.Update,
        pinned: true,
        run: static (Commands commands, Query<School> schools, Query<Creature> creatures, Query<Currents> rows) =>
        {
            if (!rows.Any())
            {
                for (var r = 0; r < Rows; r++) commands.Spawn(new Currents());
            }
            foreach (School school in schools)
            {
                uint alive = 0;
                creatures.Rows.ForEachChunk((_, from, to) => alive += (uint)(to - from));
                if (alive > school.Count)
                {
                    foreach (var (entity, creature) in creatures)
                    {
                        if (creature.Index >= school.Count) commands.Despawn(entity);
                    }
                }
                for (var i = alive; i < school.Count; i++)
                {
                    var depth = Trait(i, 2u);
                    var pick = Trait(i, 3u);
                    var angle = Trait(i, 4u) * Math.PI * 2.0;
                    var around = Trait(i, 0u) * Math.PI * 2.0;
                    var outR = 0.9 * Math.Sqrt(Trait(i, 1u));
                    var d2 = depth * depth;
                    var d4 = d2 * d2;
                    var size = (float)(0.24 + 0.2 * depth + 0.75 * d4 * d4);
                    var species = pick < 0.5 ? 0u : pick < 0.72 ? 3u : pick < 0.88 ? 1u : 2u;
                    commands.Spawn(
                        new Transform(new Vector3(
                            (float)(SimMath.Cos(around) * outR * school.Reach.X),
                            (float)(SimMath.Sin(around) * outR * school.Reach.Y),
                            (float)depth)),
                        new Sprite { Texture = school.Texture, Size = new Vector2(size) },
                        new Creature
                        {
                            Velocity = new Vector2((float)SimMath.Cos(angle), (float)SimMath.Sin(angle)),
                            Depth = (float)depth,
                            Stroke = (float)(Trait(i, 5u) * 4.0),
                            Species = species,
                            Index = i,
                        });
                }
            }
        });

    private static readonly SystemDefinition CallSystem = SystemDefinition.Define(
        "swarm.call",
        on: CoreSchedules.Update,
        run: static (Pointer pointer, TimeData time, ResMut<Call> call, Query<Mut<Transform>, Mut<Sprite>, With<Lure>> lures) =>
        {
            var t = (double)time.Elapsed;
            var (x, y, scatters) = pointer.State == PointerState.None
                ? ((float)(9.0 * SimMath.Sin(t * 0.21)), (float)(3.4 * SimMath.Sin(t * 0.34 + 1.0)), t % 9.0 > 8.5)
                : (pointer.X, pointer.Y, pointer.State == PointerState.Scatter);
            call.Value = new Call { State = scatters ? CallState.Scatter : CallState.Gather, X = x, Y = y };

            var size = (float)((scatters ? 4.6 : 2.6) * (1.0 + 0.06 * SimMath.Sin(t * 5.0)));
            var color = scatters ? new Vector4(1f, 0.3f, 0.16f, 0.95f) : new Vector4(1f, 0.86f, 0.55f, 0.9f);
            foreach (var (at, sprite, _) in lures)
            {
                at.Value = at.Value with { Translation = new Vector3(x, y, 0.8f) };
                sprite.Value = sprite.Value with { Size = new Vector2(size), Color = color };
            }
        });

    private static readonly SystemDefinition SenseSystem = SystemDefinition.Define(
        "swarm.sense",
        on: CoreSchedules.Update,
        after: ["swarm.populate"],
        run: static (Query<Creature, Transform> creatures, Query<Mut<Currents>> rows) =>
        {
            var grid = CellsOf(rows.Rows);
            if (grid.IsEmpty) return;
            grid.Clear();
            foreach (var (creature, at) in creatures)
            {
                var x = ColumnOf(at.Translation.X);
                var y = RowOf(at.Translation.Y);
                var cx = (int)Math.Floor(x);
                var cy = (int)Math.Floor(y);
                for (var k = 0; k < 4; k++)
                {
                    var kx = k & 1;
                    var ky = k >> 1;
                    var share = (kx != 0 ? x - cx : 1.0 - x + cx) * (ky != 0 ? y - cy : 1.0 - y + cy);
                    var cell = grid.Slice((cy + ky) * RowWords + (cx + kx) * CellWords, CellWords);
                    cell[0] = (float)(cell[0] + share);
                    cell[1] = (float)(cell[1] + share * creature.Velocity.X);
                    cell[2] = (float)(cell[2] + share * creature.Velocity.Y);
                }
            }
        });

    private static readonly SystemDefinition SwimSystem = SystemDefinition.Define(
        "swarm.swim",
        on: CoreSchedules.Update,
        after: ["swarm.sense", "swarm.call"],
        parallel: true,
        slicePartitions: 4,
        run: static (Query<Mut<Creature>, Mut<Transform>, Mut<Sprite>> creatures, Query<School> schools, Query<Currents> rows, Call call, TimeData time) =>
        {
            var cells = CellsOf(rows.Rows);
            if (cells.IsEmpty) return;
            var dt = Math.Min((double)time.Dt, 1.0 / 30.0);
            var now = (double)time.Elapsed;
            var scatters = call.State == CallState.Scatter;
            double lureX = call.X;
            double lureY = call.Y;

            if (!schools.TryFirst(out var school)) school = new School { Count = 1 };
            double reachX = school.Reach.X;
            double reachY = school.Reach.Y;
            var crowd = (Math.Max(school.Count, 1u) / ((4.0 * reachX * reachY) / (Cell * Cell))) * 3.4;

            foreach (var (swimmer, place, sprite) in creatures)
            {
                var creature = swimmer.Value;
                var at = place.Value;

                double vx = creature.Velocity.X;
                double vy = creature.Velocity.Y;
                double px = at.Translation.X;
                double py = at.Translation.Y;
                double depth = creature.Depth;
                var species = creature.Species;
                var index = creature.Index;
                var nerve = (index * 0.618034) % 1.0;

                var x = ColumnOf(px);
                var y = RowOf(py);
                var cx = (int)Math.Floor(x);
                var cy = (int)Math.Floor(y);
                var fx = x - cx;
                var fy = y - cy;
                var a = (cy * Columns + cx) * CellWords;
                var b = a + Columns * CellWords;
                double n00 = cells[a];
                double n10 = cells[a + CellWords];
                double n01 = cells[b];
                double n11 = cells[b + CellWords];
                var w00 = (1.0 - fx) * (1.0 - fy);
                var w10 = fx * (1.0 - fy);
                var w01 = (1.0 - fx) * fy;
                var w11 = fx * fy;
                var near = n00 * w00 + n10 * w10 + n01 * w01 + n11 * w11;
                var slopeX = ((n10 - n00) * (1.0 - fy) + (n11 - n01) * fy) / crowd;
                var slopeY = ((n01 - n00) * (1.0 - fx) + (n11 - n10) * fx) / crowd;
                double ax = 0.0, ay = 0.0;
                var press = near > crowd ? -9.0 : 2.2;
                ax += press * slopeX;
                ay += press * slopeY;

                double curFright = creature.Fright;
                if (near > 0.5)
                {
                    var flowX = w00 * cells[a + 1] + w10 * cells[a + CellWords + 1] + w01 * cells[b + 1] + w11 * cells[b + CellWords + 1];
                    var flowY = w00 * cells[a + 2] + w10 * cells[a + CellWords + 2] + w01 * cells[b + 2] + w11 * cells[b + CellWords + 2];
                    var calm = 2.4 * (1.0 - 0.8 * curFright);
                    ax += (flowX / near - vx) * calm;
                    ay += (flowY / near - vy) * calm;
                }

                var dx = lureX - px;
                var dy = lureY - py;
                var distance = Math.Sqrt(dx * dx + dy * dy) + 1e-3;
                var ux = dx / distance;
                var uy = dy / distance;
                var fright = curFright * (1.0 - 1.1 * dt);
                if (scatters)
                {
                    var dr = distance / 6.5;
                    var force = SimMath.Exp(-(dr * dr)) * (0.35 + nerve);
                    ax -= ux * force * 60.0;
                    ay -= uy * force * 60.0;
                    fright = Math.Max(fright, Math.Min(1.0, force * 1.6));
                }
                else
                {
                    var pull = 8.0 * Math.Min(1.0, distance / 2.5) * (1.0 - 0.7 * fright);
                    var dr = distance / 5.0;
                    var turn = 5.0 * SimMath.Exp(-(dr * dr));
                    ax += ux * pull - uy * turn;
                    ay += uy * pull + ux * turn;
                }

                var way = index * 2.399963 + now * (0.5 + 1.1 * depth);
                ax += 2.0 * SimMath.Cos(way + SimMath.Sin(now * 1.7 + index));
                ay += 2.0 * SimMath.Sin(way);
                var rx = px / reachX;
                var ry = py / reachY;
                var outDist = Math.Sqrt(rx * rx + ry * ry) - 1.02 + 0.3 * nerve;
                if (outDist > 0.0)
                {
                    ax -= rx * outDist * 60.0;
                    ay -= ry * outDist * 60.0;
                }

                vx += ax * dt;
                vy += ay * dt;
                var speed = Math.Sqrt(vx * vx + vy * vy) + 1e-6;
                var fastest = (2.6 + 2.8 * depth) * (1.0 + 1.5 * fright);
                var kept = Math.Min(Math.Max(speed, 0.6), fastest);
                vx *= kept / speed;
                vy *= kept / speed;
                px += vx * dt;
                py += vy * dt;

                var stroke = (creature.Stroke + (3.0 + 2.6 * kept) * dt) % 4.0;
                creature.Velocity = new Vector2((float)vx, (float)vy);
                creature.Fright = (float)fright;
                creature.Stroke = (float)stroke;
                swimmer.Value = creature;

                var cos = vx / kept;
                var rz = (float)(Math.Sqrt(Math.Max(0.0, (1.0 - cos) / 2.0)) * (vy < 0.0 ? -1.0 : 1.0));
                var rw = (float)Math.Sqrt(Math.Max(0.0, (1.0 + cos) / 2.0));
                place.Value = at with
                {
                    Translation = new Vector3((float)px, (float)py, at.Translation.Z),
                    Rotation = new Quaternion(0f, 0f, rz, rw),
                };

                var tint = Tints[species & 3u];
                var light = (float)(0.22 + 0.78 * depth);
                var dg = distance / 4.0;
                var glow = (float)(0.75 + 0.5 * SimMath.Exp(-(dg * dg)) + 0.025 * py);
                var own = SimMath.Lerp(tint, Frightened, (float)fright);
                var rgb = Vector3.Max(Vector3.Zero, SimMath.Lerp(Deep, own, light) * glow);
                sprite.Value = sprite.Value with
                {
                    Color = new Vector4(rgb, (float)(0.55 + 0.45 * depth)),
                    Rect = new Vector4((float)(Math.Floor(stroke) / 4.0), (float)(species / 4.0), 0.25f, 0.25f),
                };
            }
        });

    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "swarm.hud",
        on: CoreSchedules.PostUpdate,
        edit: EditPolicy.Skip,
        run: static (Timing timing, ScreenPrinter screen, Query<School> schools) =>
        {
            foreach (School school in schools)
            {
                var times = timing.FrameMs > 0.0
                    ? string.Create(CultureInfo.InvariantCulture, $" | frame {timing.FrameMs:F1} ms | step {timing.StepMs:F1} ms")
                    : string.Empty;
                screen.Print($"{school.Count} creatures{times}", key: "swarm.count", seconds: 0);
                screen.Print("Move: gather | Press: scatter | Up/Down: how many", key: "swarm.keys", seconds: 0, color: new ScreenColor(0.6f, 0.8f, 0.85f));
            }
        });

    /// <summary>
    /// The swarm: ten thousand Sprites that school like fish. They sense one another through a grid of
    /// densities and velocities, gather around the pointer, and scatter from it while it is pressed.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "swarm",
        register:
        [
            School.Definition, Creature.Definition, Lure.Definition, Pointer.Definition, Call.Definition, Currents.Definition, Timing.Definition,
            InputSystem, PopulateSystem, CallSystem, SenseSystem, SwimSystem, HudSystem,
        ],
        startSync: static (ctx, _) =>
        {
            var timing = new Timing(ctx.Host.Now);
            ctx.World.SetResource(timing);
            ctx.OnStep(timing.End);
        });
}
