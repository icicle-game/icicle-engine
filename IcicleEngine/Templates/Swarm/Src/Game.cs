using System;
using System.Globalization;
using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>How many creatures there are, what they look like and the waters they keep to.</summary>
[IcicleComponent("swarm.School")]
public partial struct SchoolComponent
{
    [IcicleField(Default = 10_000u, Min = 0, Max = 50_000)]
    public uint Count;

    [IcicleField(AssetKind = "icicle.texture")]
    public AssetHandle Texture;

    [IcicleField(Default = new float[] { 17f, 9.2f })]
    public Vector2 Reach;
}

/// <summary>Per-creature swimming state.</summary>
[IcicleComponent("swarm.Creature")]
public partial struct CreatureComponent
{
    public Vector2 Velocity;
    public float Depth;
    public float Stroke;
    public float Fright;
    public uint Species;
    public uint Index;
}

public static class Game
{
    private const double Cell = 0.8;
    private const int Columns = 48;
    private const int Rows = 28;
    private const int CellWords = 3;

    private static readonly uint[] Counts = [1_000u, 2_500u, 5_000u, 10_000u, 20_000u, 30_000u, 50_000u];

    /// <summary>How many creatures there are, what they look like and the waters they keep to.</summary>
    public static ComponentDefinition<SchoolComponent> School => SchoolComponent.Definition;

    /// <summary>Per-creature swimming state.</summary>
    public static ComponentDefinition<CreatureComponent> Creature => CreatureComponent.Definition;

    /// <summary>Marks the Entity that shows where the school gathers.</summary>
    public static ComponentDefinition Lure { get; } = ComponentDefinition.DefineTag("swarm.Lure");

    /// <summary>What the player wants, in world meters; <c>none</c> lets the lure wander by itself.</summary>
    public static ResourceDefinition Pointer { get; } = ResourceDefinition.Define(
        "swarm.Pointer",
        ComponentSchema.Create(
            ("state", FieldSchema.EnumOf("none", "gather", "scatter")),
            ("at", FieldSchema.Vec2f)));

    /// <summary>Where the school goes to, or flees from, this Step.</summary>
    public static ResourceDefinition Call { get; } = ResourceDefinition.Define(
        "swarm.Call",
        ComponentSchema.Create(
            ("state", FieldSchema.EnumOf("gather", "scatter")),
            ("at", FieldSchema.Vec2f)));

    /// <summary>A row of the grid around the origin on which creatures sense one another.</summary>
    public static ComponentDefinition Currents { get; } = ComponentDefinition.Define(
        "swarm.Currents",
        ComponentSchema.Create(("cells", FieldSchema.Array(FieldSchema.F32, Columns * CellWords))));

    private sealed class ConsoleState
    {
        public required Func<RenderViews?> Views { get; init; }
        public required Func<double?> Now { get; init; }
        public double? Began;
        public double? Last;
        public double FrameMs;
        public double StepMs;
    }

    private static readonly ObjectResourceDefinition<ConsoleState> ConsoleRes =
        ResourceDefinition.DefineObject<ConsoleState>("swarm.Console", state: false);

    private static readonly int PtrStateOff = Pointer.Schema.GetField("state").WordOffset;
    private static readonly int PtrAtOff = Pointer.Schema.GetField("at").WordOffset;
    private static readonly int CallStateOff = Call.Schema.GetField("state").WordOffset;
    private static readonly int CallAtOff = Call.Schema.GetField("at").WordOffset;

    private static readonly Vector3[] Tints =
    [
        new(0.22f, 0.95f, 0.86f),
        new(0.62f, 0.5f, 1.0f),
        new(1.0f, 0.72f, 0.3f),
        new(1.0f, 0.4f, 0.46f),
    ];
    private static readonly Vector3 Frightened = new(1.0f, 0.86f, 0.62f);
    private static readonly Vector3 Deep = new(0.03f, 0.17f, 0.3f);

    private static double Smooth(double shown, double ms) => shown == 0.0 ? ms : shown + (ms - shown) * 0.05;
    private static double ColumnOf(double x) => Math.Min(Columns - 1.001, Math.Max(0.0, x / Cell + Columns / 2.0 - 0.5));
    private static double RowOf(double y) => Math.Min(Rows - 1.001, Math.Max(0.0, y / Cell + Rows / 2.0 - 0.5));

    private static bool TryGetCells(Query rows, out ColumnView col)
    {
        var found = false;
        ColumnView result = default;
        rows.ForEachChunk((chunk, _, _) =>
        {
            if (!found && chunk.TryGetColumn(Currents, out var view))
            {
                result = view;
                found = true;
            }
        });
        col = result;
        return found;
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
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(HostInputPlugin.InputFrame),
            ["console"] = SystemParam.Res(ConsoleRes),
            ["pointer"] = SystemParam.ResMut(Pointer),
            ["schools"] = SystemParam.Query([QueryTerm.Write(School)]),
        },
        run: static ctx =>
        {
            var console = ctx.Resource<ConsoleState>("console");
            var now = console.Now();
            if (now.HasValue)
            {
                if (console.Last.HasValue)
                    console.FrameMs = Smooth(console.FrameMs, now.Value - console.Last.Value);
                console.Last = console.Began = now.Value;
            }
            var input = ctx.Resource<InputFrameStore>("input");
            var events = input.Events;
            var schools = ctx.Query("schools");
            var ptrWords = ctx.ResourceWords("pointer");

            for (var i = 0; i < events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                var ev = events[i];
                if (ev is KeyInputEvent { Phase: KeyPhase.Down } ke)
                {
                    var way = ke.Code == "ArrowUp" ? 1 : ke.Code == "ArrowDown" ? -1 : 0;
                    if (way == 0) continue;
                    schools.ForEach((_, row) =>
                    {
                        var s = row.Get(School);
                        var next = s.Count;
                        if (way > 0)
                        {
                            for (var k = 0; k < Counts.Length; k++)
                            {
                                if (Counts[k] > s.Count) { next = Counts[k]; break; }
                            }
                        }
                        else
                        {
                            for (var k = Counts.Length - 1; k >= 0; k--)
                            {
                                if (Counts[k] < s.Count) { next = Counts[k]; break; }
                            }
                        }
                        s.Count = next;
                        row.Set(School, in s);
                    });
                }
                else if (ev is FocusInputEvent { Focused: false })
                {
                    ptrWords[PtrStateOff] = 0u; // none
                }
                else if (ev is PointerInputEvent pe)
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
                    ptrWords[PtrStateOff] = pe.Buttons != 0 ? 2u : 1u; // scatter : gather
                    ptrWords[PtrAtOff] = BitConverter.SingleToUInt32Bits((float)((((pe.X - vx) / vw) * 2.0 - 1.0) / p[0] + t[3]));
                    ptrWords[PtrAtOff + 1] = BitConverter.SingleToUInt32Bits((float)((1.0 - ((pe.Y - vy) / vh) * 2.0) / p[5] + t[7]));
                }
            }
        });

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "swarm.populate",
        on: CoreSchedules.Update,
        pinned: true,
        paramsMap: new()
        {
            ["schools"] = SystemParam.Query([QueryTerm.Read(School)]),
            ["creatures"] = SystemParam.Query([QueryTerm.Read(Creature)]),
            ["rows"] = SystemParam.Query([QueryTerm.Read(Currents)]),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var cmd = ctx.Commands;
            if (!ctx.Query("rows").Any())
            {
                for (var r = 0; r < Rows; r++) cmd.Spawn(Currents.Init());
            }
            var creatures = ctx.Query("creatures");
            ctx.Query("schools").ForEach((_, srow) =>
            {
                var school = srow.Get(School);
                var count = school.Count;
                var texture = school.Texture.Value;
                var reach = school.Reach;
                uint alive = 0;
                creatures.ForEachChunk((_, from, to) => alive += (uint)(to - from));
                if (alive > count)
                {
                    creatures.ForEachChunk((chunk, from, to) =>
                    {
                        if (!chunk.TryGetColumn(Creature, out var cCol)) return;
                        var entities = chunk.Entities;
                        for (var i = from; i < to; i++)
                        {
                            if (cCol.Get<CreatureComponent>(i).Index >= count)
                                cmd.Despawn(entities[i]);
                        }
                    });
                }
                for (var i = alive; i < count; i++)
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
                    var sprite = SpriteRow.Default;
                    sprite.Texture = texture;
                    sprite.Size = new Vector2(size);
                    cmd.Spawn(
                        CoreComponents.Transform.Init(TransformData.Identity with
                        {
                            Translation = new Vector3(
                                (float)(Math.Cos(around) * outR * reach.X),
                                (float)(Math.Sin(around) * outR * reach.Y),
                                (float)depth),
                        }),
                        SpriteComponents.Sprite.Init(in sprite),
                        Creature.Init(new CreatureComponent
                        {
                            Velocity = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)),
                            Depth = (float)depth,
                            Stroke = (float)(Trait(i, 5u) * 4.0),
                            Species = species,
                            Index = i,
                        }));
                }
            });
        });

    private static readonly SystemDefinition CallSystem = SystemDefinition.Define(
        "swarm.call",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["pointer"] = SystemParam.Res(Pointer),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["call"] = SystemParam.ResMut(Call),
            ["lures"] = SystemParam.Query([QueryTerm.Read(Lure), QueryTerm.Write(CoreComponents.Transform), QueryTerm.Write(SpriteComponents.Sprite)]),
        },
        run: static ctx =>
        {
            var t = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            var ptrWords = ctx.ReadResourceWords("pointer");
            var callWords = ctx.ResourceWords("call");
            var ptrState = ptrWords[PtrStateOff];
            float x, y;
            bool scatters;
            if (ptrState == 0u)
            {
                scatters = (t % 9.0) > 8.5;
                callWords[CallStateOff] = scatters ? 1u : 0u;
                x = (float)(9.0 * Math.Sin(t * 0.21));
                y = (float)(3.4 * Math.Sin(t * 0.34 + 1.0));
                callWords[CallAtOff] = BitConverter.SingleToUInt32Bits(x);
                callWords[CallAtOff + 1] = BitConverter.SingleToUInt32Bits(y);
            }
            else
            {
                scatters = ptrState == 2u;
                callWords[CallStateOff] = scatters ? 1u : 0u;
                callWords[CallAtOff] = ptrWords[PtrAtOff];
                callWords[CallAtOff + 1] = ptrWords[PtrAtOff + 1];
                x = BitConverter.UInt32BitsToSingle(ptrWords[PtrAtOff]);
                y = BitConverter.UInt32BitsToSingle(ptrWords[PtrAtOff + 1]);
            }

            var size = (float)((scatters ? 4.6 : 2.6) * (1.0 + 0.06 * Math.Sin(t * 5.0)));
            var color = scatters
                ? new Vector4(1f, 0.3f, 0.16f, 0.95f)
                : new Vector4(1f, 0.86f, 0.55f, 0.9f);
            ctx.Query("lures").ForEach((_, row) =>
            {
                row.Set(CoreComponents.Transform, row.Get(CoreComponents.Transform) with { Translation = new Vector3(x, y, 0.8f) });
                var sp = row.Get(SpriteComponents.Sprite);
                sp.Size = new Vector2(size);
                sp.Color = color;
                row.Set(SpriteComponents.Sprite, in sp);
            });
        });

    private static readonly SystemDefinition SenseSystem = SystemDefinition.Define(
        "swarm.sense",
        on: CoreSchedules.Update,
        after: ["swarm.populate"],
        paramsMap: new()
        {
            ["creatures"] = SystemParam.Query([QueryTerm.Read(Creature), QueryTerm.Read(CoreComponents.Transform)]),
            ["rows"] = SystemParam.Query([QueryTerm.Write(Currents)]),
        },
        run: static ctx =>
        {
            if (!TryGetCells(ctx.Query("rows"), out var cellsCol)) return;
            cellsCol.Floats.Slice(0, Rows * Columns * CellWords).Clear();

            ctx.Query("creatures").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Creature, out var cCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var tCol))
                {
                    return;
                }
                var grid = cellsCol.Floats;
                for (var i = from; i < to; i++)
                {
                    var vel = cCol.Get<CreatureComponent>(i).Velocity;
                    var pos = tCol.Get<TransformData>(i).Translation;
                    var x = ColumnOf(pos.X);
                    var y = RowOf(pos.Y);
                    var cx = (int)Math.Floor(x);
                    var cy = (int)Math.Floor(y);
                    for (var k = 0; k < 4; k++)
                    {
                        var kx = k & 1;
                        var ky = k >> 1;
                        var share = (kx != 0 ? x - cx : 1.0 - x + cx) * (ky != 0 ? y - cy : 1.0 - y + cy);
                        var at = ((cy + ky) * Columns + cx + kx) * CellWords;
                        grid[at] = (float)(grid[at] + share);
                        grid[at + 1] = (float)(grid[at + 1] + share * vel.X);
                        grid[at + 2] = (float)(grid[at + 2] + share * vel.Y);
                    }
                }
            });
        });

    private static readonly SystemDefinition SwimSystem = SystemDefinition.Define(
        "swarm.swim",
        on: CoreSchedules.Update,
        after: ["swarm.sense", "swarm.call"],
        paramsMap: new()
        {
            ["creatures"] = SystemParam.ParallelQuery(
                [QueryTerm.Write(Creature), QueryTerm.Write(CoreComponents.Transform), QueryTerm.Write(SpriteComponents.Sprite)],
                slicePartitions: 4),
            ["schools"] = SystemParam.Query([QueryTerm.Read(School)]),
            ["rows"] = SystemParam.Query([QueryTerm.Read(Currents)]),
            ["call"] = SystemParam.Res(Call),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            if (!TryGetCells(ctx.Query("rows"), out var cellsCol)) return;
            var timeWords = ctx.ReadResourceWords("time");
            var dt = Math.Min((double)BitConverter.UInt32BitsToSingle(timeWords[0]), 1.0 / 30.0);
            var now = (double)BitConverter.UInt32BitsToSingle(timeWords[1]);
            var callWords = ctx.ReadResourceWords("call");
            var scatters = callWords[CallStateOff] == 1u;
            double lureX = BitConverter.UInt32BitsToSingle(callWords[CallAtOff]);
            double lureY = BitConverter.UInt32BitsToSingle(callWords[CallAtOff + 1]);

            double reachX = 17.0, reachY = 9.2;
            uint count = 1u;
            ctx.Query("schools").ForEach((_, srow) =>
            {
                var s = srow.Get(School);
                reachX = s.Reach.X;
                reachY = s.Reach.Y;
                count = Math.Max(s.Count, 1u);
            });
            var crowd = (count / ((4.0 * reachX * reachY) / (Cell * Cell))) * 3.4;

            ctx.Query("creatures").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Creature, out var cCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var tCol) ||
                    !chunk.TryGetColumn(SpriteComponents.Sprite, out var sCol))
                {
                    return;
                }
                var cells = cellsCol.Floats;

                for (var i = from; i < to; i++)
                {
                    var creature = cCol.Get<CreatureComponent>(i);
                    var tx = tCol.Get<TransformData>(i);
                    var sp = sCol.Get<SpriteRow>(i);

                    double vx = creature.Velocity.X;
                    double vy = creature.Velocity.Y;
                    double px = tx.Translation.X;
                    double py = tx.Translation.Y;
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
                        var force = Math.Exp(-(dr * dr)) * (0.35 + nerve);
                        ax -= ux * force * 60.0;
                        ay -= uy * force * 60.0;
                        fright = Math.Max(fright, Math.Min(1.0, force * 1.6));
                    }
                    else
                    {
                        var pull = 8.0 * Math.Min(1.0, distance / 2.5) * (1.0 - 0.7 * fright);
                        var dr = distance / 5.0;
                        var turn = 5.0 * Math.Exp(-(dr * dr));
                        ax += ux * pull - uy * turn;
                        ay += uy * pull + ux * turn;
                    }

                    var way = index * 2.399963 + now * (0.5 + 1.1 * depth);
                    ax += 2.0 * Math.Cos(way + Math.Sin(now * 1.7 + index));
                    ay += 2.0 * Math.Sin(way);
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
                    cCol.Set(i, in creature);

                    var cos = vx / kept;
                    var rz = (float)(Math.Sqrt(Math.Max(0.0, (1.0 - cos) / 2.0)) * (vy < 0.0 ? -1.0 : 1.0));
                    var rw = (float)Math.Sqrt(Math.Max(0.0, (1.0 + cos) / 2.0));
                    tCol.Set(i, tx with
                    {
                        Translation = new Vector3((float)px, (float)py, tx.Translation.Z),
                        Rotation = new Vector4(0f, 0f, rz, rw),
                    });

                    var tint = Tints[species & 3u];
                    var light = (float)(0.22 + 0.78 * depth);
                    var dg = distance / 4.0;
                    var glow = (float)(0.75 + 0.5 * Math.Exp(-(dg * dg)) + 0.025 * py);
                    var own = Vector3.Lerp(tint, Frightened, (float)fright);
                    var rgb = Vector3.Max(Vector3.Zero, Vector3.Lerp(Deep, own, light) * glow);
                    sp.Color = new Vector4(rgb, (float)(0.55 + 0.45 * depth));
                    sp.Rect = new Vector4((float)(Math.Floor(stroke) / 4.0), (float)(species / 4.0), 0.25f, 0.25f);
                    sCol.Set(i, in sp);
                }
            });
        });

    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "swarm.hud",
        on: CoreSchedules.PostUpdate,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["console"] = SystemParam.Res(ConsoleRes),
            ["schools"] = SystemParam.Query([QueryTerm.Read(School)]),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var console = ctx.Resource<ConsoleState>("console");
            ctx.Query("schools").ForEach((_, row) =>
            {
                var count = row.Get(School).Count;
                var times = console.FrameMs > 0.0
                    ? string.Create(CultureInfo.InvariantCulture, $" | frame {console.FrameMs:F1} ms | step {console.StepMs:F1} ms")
                    : string.Empty;
                ctx.Screen.Print($"{count} creatures{times}", new ScreenPrintOptions
                {
                    Key = "swarm.count",
                    Duration = Optional<double?>.Some(0.0),
                });
                ctx.Screen.Print("Move: gather | Press: scatter | Up/Down: how many", new ScreenPrintOptions
                {
                    Key = "swarm.keys",
                    Duration = Optional<double?>.Some(0.0),
                    Color = new ScreenColor(0.6f, 0.8f, 0.85f),
                });
            });
        });

    /// <summary>
    /// The swarm: ten thousand Sprites that school like fish. They sense one another through a grid of
    /// densities and velocities, gather around the pointer, and scatter from it while it is pressed.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "swarm",
        requires: [RenderPlugins.Default, HostInputPlugin.Instance],
        register:
        [
            School, Creature, Lure, Pointer, Call, Currents, ConsoleRes,
            InputSystem, PopulateSystem, CallSystem, SenseSystem, SwimSystem, HudSystem,
        ],
        startSync: static (ctx, _) =>
        {
            var console = new ConsoleState
            {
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
