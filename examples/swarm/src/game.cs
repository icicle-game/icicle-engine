using System;
using System.Globalization;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Types;

public static class Game
{
    private const double Cell = 0.8;
    private const int Columns = 48;
    private const int Rows = 28;
    private const int CellWords = 3;

    private static readonly uint[] Counts = [1_000u, 2_500u, 5_000u, 10_000u, 20_000u, 30_000u, 50_000u];

    /// <summary>How many creatures there are, what they look like and the waters they keep to.</summary>
    public static ComponentDefinition School { get; } = ComponentDefinition.Define(
        "swarm.School",
        ComponentSchema.Create(
            ("count", FieldSchema.U32.Default(10_000u).Bounds(min: 0, max: 50_000)),
            ("texture", FieldSchema.AssetRef("icicle.texture")),
            ("reach", FieldSchema.Vec2f.Default(new[] { 17f, 9.2f }))));

    /// <summary>Per-creature swimming state.</summary>
    public static ComponentDefinition Creature { get; } = ComponentDefinition.Define(
        "swarm.Creature",
        ComponentSchema.Create(
            ("velocity", FieldSchema.Vec2f),
            ("depth", FieldSchema.F32),
            ("stroke", FieldSchema.F32),
            ("fright", FieldSchema.F32),
            ("species", FieldSchema.U32),
            ("index", FieldSchema.U32)));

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
        public required IHostInput? Input { get; init; }
        public required Func<RenderViews?> Views { get; init; }
        public required Func<double?> Now { get; init; }
        public double? Began;
        public double? Last;
        public double FrameMs;
        public double StepMs;
    }

    private static readonly ResourceDefinition ConsoleRes =
        ResourceDefinition.DefineObject<ConsoleState>("swarm.Console", state: false);

    // Precomputed field word offsets and XOR default masks for zero-allocation chunk loops.
    private static readonly int CVelOff = Creature.Schema.GetField("velocity").WordOffset;
    private static readonly int CDepthOff = Creature.Schema.GetField("depth").WordOffset;
    private static readonly int CStrokeOff = Creature.Schema.GetField("stroke").WordOffset;
    private static readonly int CFrightOff = Creature.Schema.GetField("fright").WordOffset;
    private static readonly int CSpeciesOff = Creature.Schema.GetField("species").WordOffset;
    private static readonly int CIndexOff = Creature.Schema.GetField("index").WordOffset;

    private static readonly int TTransOff = CoreComponents.Transform.Schema.GetField("translation").WordOffset;
    private static readonly int TRotOff = CoreComponents.Transform.Schema.GetField("rotation").WordOffset;
    private static readonly uint TRotWMask = CoreComponents.Transform.Schema.GetField("rotation").Field.Mask![3];

    private static readonly int SColorOff = SpriteComponents.Sprite.Schema.GetField("color").WordOffset;
    private static readonly uint[] SColorMask = SpriteComponents.Sprite.Schema.GetField("color").Field.Mask!;
    private static readonly int SRectOff = SpriteComponents.Sprite.Schema.GetField("rect").WordOffset;
    private static readonly uint[] SRectMask = SpriteComponents.Sprite.Schema.GetField("rect").Field.Mask!;

    private static readonly int PtrStateOff = Pointer.Schema.GetField("state").WordOffset;
    private static readonly int PtrAtOff = Pointer.Schema.GetField("at").WordOffset;
    private static readonly int CallStateOff = Call.Schema.GetField("state").WordOffset;
    private static readonly int CallAtOff = Call.Schema.GetField("at").WordOffset;

    private static readonly double[][] Tints =
    [
        [0.22, 0.95, 0.86],
        [0.62, 0.5, 1.0],
        [1.0, 0.72, 0.3],
        [1.0, 0.4, 0.46],
    ];
    private static readonly double[] Frightened = [1.0, 0.86, 0.62];
    private static readonly double[] Deep = [0.03, 0.17, 0.3];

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
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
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
                {
                    console.FrameMs = Smooth(console.FrameMs, now.Value - console.Last.Value);
                }
                console.Last = console.Began = now.Value;
            }
            var events = console.Input?.Drain();
            if (events is null) return;
            var schools = ctx.Query("schools");
            var ptrWords = ctx.ResourceWords("pointer");

            for (var i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev is KeyInputEvent { Phase: KeyPhase.Down } ke)
                {
                    var way = ke.Code == "ArrowUp" ? 1 : ke.Code == "ArrowDown" ? -1 : 0;
                    if (way == 0) continue;
                    schools.ForEach((_, row) =>
                    {
                        var cur = row.GetField<uint>(School, "count");
                        var next = cur;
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
                        row.SetField(School, "count", next);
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
                var count = srow.GetField<uint>(School, "count");
                var texture = srow.GetField<uint>(School, "texture");
                var reach = srow.GetField<float[]>(School, "reach");
                uint alive = 0;
                creatures.ForEachChunk((_, from, to) => alive += (uint)(to - from));
                if (alive > count)
                {
                    creatures.ForEach((e, crow) =>
                    {
                        if (crow.GetField<uint>(Creature, "index") >= count) cmd.Despawn(e);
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
                    cmd.Spawn(
                        CoreComponents.Transform.Init(("translation", new float[]
                        {
                            (float)(Math.Cos(around) * outR * reach[0]),
                            (float)(Math.Sin(around) * outR * reach[1]),
                            (float)depth,
                        })),
                        SpriteComponents.Sprite.Init(
                            ("texture", texture),
                            ("size", new float[] { size, size })),
                        Creature.Init(
                            ("velocity", new float[] { (float)Math.Cos(angle), (float)Math.Sin(angle) }),
                            ("depth", (float)depth),
                            ("stroke", (float)(Trait(i, 5u) * 4.0)),
                            ("species", species),
                            ("index", i)));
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
                ? new float[] { 1f, 0.3f, 0.16f, 0.95f }
                : new float[] { 1f, 0.86f, 0.55f, 0.9f };
            ctx.Query("lures").ForEach((_, row) =>
            {
                row.SetField(CoreComponents.Transform, "translation", new float[] { x, y, 0.8f });
                row.SetField(SpriteComponents.Sprite, "size", new float[] { size, size });
                row.SetField(SpriteComponents.Sprite, "color", color);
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
            var cells = cellsCol.Floats;
            cells.Slice(0, Rows * Columns * CellWords).Clear();

            ctx.Query("creatures").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Creature, out var cCol) || !chunk.TryGetColumn(CoreComponents.Transform, out var tCol))
                    return;
                var cf = cCol.Floats;
                var cStride = cCol.StrideWords;
                var tf = tCol.Floats;
                var tStride = tCol.StrideWords;
                var grid = cellsCol.Floats;

                for (var i = from; i < to; i++)
                {
                    var cb = i * cStride;
                    var tb = i * tStride;
                    double vx = cf[cb + CVelOff];
                    double vy = cf[cb + CVelOff + 1];
                    var x = ColumnOf(tf[tb + TTransOff]);
                    var y = RowOf(tf[tb + TTransOff + 1]);
                    var cx = (int)Math.Floor(x);
                    var cy = (int)Math.Floor(y);
                    for (var k = 0; k < 4; k++)
                    {
                        var kx = k & 1;
                        var ky = k >> 1;
                        var share = (kx != 0 ? x - cx : 1.0 - x + cx) * (ky != 0 ? y - cy : 1.0 - y + cy);
                        var at = ((cy + ky) * Columns + cx + kx) * CellWords;
                        grid[at] = (float)(grid[at] + share);
                        grid[at + 1] = (float)(grid[at + 1] + share * vx);
                        grid[at + 2] = (float)(grid[at + 2] + share * vy);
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
                var r = srow.GetField<float[]>(School, "reach");
                reachX = r[0];
                reachY = r[1];
                count = Math.Max(srow.GetField<uint>(School, "count"), 1u);
            });
            var crowd = (count / ((4.0 * reachX * reachY) / (Cell * Cell))) * 3.4;

            var colorMask0 = SColorMask[0];
            var colorMask1 = SColorMask[1];
            var colorMask2 = SColorMask[2];
            var colorMask3 = SColorMask[3];
            var rectMask0 = SRectMask[0];
            var rectMask1 = SRectMask[1];
            var rectMask2 = SRectMask[2];
            var rectMask3 = SRectMask[3];
            var quarterBits = BitConverter.SingleToUInt32Bits(0.25f);

            ctx.Query("creatures").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Creature, out var cCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var tCol) ||
                    !chunk.TryGetColumn(SpriteComponents.Sprite, out var sCol))
                {
                    return;
                }
                var cf = cCol.Floats;
                var cu = cCol.Words;
                var cStride = cCol.StrideWords;
                var tf = tCol.Floats;
                var tu = tCol.Words;
                var tStride = tCol.StrideWords;
                var su = sCol.Words;
                var sStride = sCol.StrideWords;
                var cells = cellsCol.Floats;

                for (var i = from; i < to; i++)
                {
                    var cb = i * cStride;
                    var tb = i * tStride;
                    var sb = i * sStride;

                    double vx = cf[cb + CVelOff];
                    double vy = cf[cb + CVelOff + 1];
                    double px = tf[tb + TTransOff];
                    double py = tf[tb + TTransOff + 1];
                    double depth = cf[cb + CDepthOff];
                    var species = cu[cb + CSpeciesOff];
                    var index = cu[cb + CIndexOff];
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

                    double curFright = cf[cb + CFrightOff];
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

                    var stroke = (cf[cb + CStrokeOff] + (3.0 + 2.6 * kept) * dt) % 4.0;
                    cf[cb + CVelOff] = (float)vx;
                    cf[cb + CVelOff + 1] = (float)vy;
                    cf[cb + CFrightOff] = (float)fright;
                    cf[cb + CStrokeOff] = (float)stroke;

                    var cos = vx / kept;
                    tf[tb + TTransOff] = (float)px;
                    tf[tb + TTransOff + 1] = (float)py;
                    var rz = (float)(Math.Sqrt(Math.Max(0.0, (1.0 - cos) / 2.0)) * (vy < 0.0 ? -1.0 : 1.0));
                    var rw = (float)Math.Sqrt(Math.Max(0.0, (1.0 + cos) / 2.0));
                    tu[tb + TRotOff + 2] = BitConverter.SingleToUInt32Bits(rz);
                    tu[tb + TRotOff + 3] = BitConverter.SingleToUInt32Bits(rw) ^ TRotWMask;

                    var tint = Tints[species & 3u];
                    var light = 0.22 + 0.78 * depth;
                    var dg = distance / 4.0;
                    var glow = 0.75 + 0.5 * Math.Exp(-(dg * dg)) + 0.025 * py;
                    var own0 = tint[0] * (1.0 - fright) + Frightened[0] * fright;
                    var own1 = tint[1] * (1.0 - fright) + Frightened[1] * fright;
                    var own2 = tint[2] * (1.0 - fright) + Frightened[2] * fright;
                    su[sb + SColorOff] = BitConverter.SingleToUInt32Bits((float)Math.Max(0.0, (Deep[0] + (own0 - Deep[0]) * light) * glow)) ^ colorMask0;
                    su[sb + SColorOff + 1] = BitConverter.SingleToUInt32Bits((float)Math.Max(0.0, (Deep[1] + (own1 - Deep[1]) * light) * glow)) ^ colorMask1;
                    su[sb + SColorOff + 2] = BitConverter.SingleToUInt32Bits((float)Math.Max(0.0, (Deep[2] + (own2 - Deep[2]) * light) * glow)) ^ colorMask2;
                    su[sb + SColorOff + 3] = BitConverter.SingleToUInt32Bits((float)(0.55 + 0.45 * depth)) ^ colorMask3;

                    su[sb + SRectOff] = BitConverter.SingleToUInt32Bits((float)(Math.Floor(stroke) / 4.0)) ^ rectMask0;
                    su[sb + SRectOff + 1] = BitConverter.SingleToUInt32Bits((float)(species / 4.0)) ^ rectMask1;
                    su[sb + SRectOff + 2] = quarterBits ^ rectMask2;
                    su[sb + SRectOff + 3] = quarterBits ^ rectMask3;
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
                var count = row.GetField<uint>(School, "count");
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
        requires: [RenderPlugins.Default],
        register:
        [
            School, Creature, Lure, Pointer, Call, Currents, ConsoleRes,
            InputSystem, PopulateSystem, CallSystem, SenseSystem, SwimSystem, HudSystem,
        ],
        startSync: static (ctx, _) =>
        {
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
