using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>Selects the workload tier (0 = smoke, 1 = default, 2 = heavy, 3 = extreme).</summary>
[IcicleComponent("stress.Config")]
public partial struct StressConfigComponent
{
    [IcicleField(Default = 1u, Min = 0, Max = 3)]
    public uint Tier;
}

/// <summary>Declarative texture handle baked with the scene.</summary>
[IcicleComponent("stress.Assets")]
public partial struct StressAssetsComponent
{
    [IcicleField(AssetKind = "icicle.texture")]
    public AssetHandle Creatures;
}

/// <summary>Per-sprite boids/vortex simulation state.</summary>
[IcicleComponent("stress.Boid")]
public partial struct StressBoidComponent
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
    private const int Columns = 48;
    private const int Rows = 28;
    private const int CellStride = 3; // density, sumVx, sumVy
    private const float ReachX = 20.5f;
    private const float ReachY = 11.2f;
    private const float InvCellX = Columns / (2.0f * ReachX);
    private const float InvCellY = Rows / (2.0f * ReachY);
    private const int SortGroupCount = 8;

    private static readonly string[] TierNames = ["smoke", "default", "heavy", "extreme"];
    private static readonly int[] SpriteCounts = [2_000, 50_000, 200_000, 500_000];

    private static readonly Vector3[] Tints =
    [
        new(0.22f, 0.95f, 0.86f),
        new(0.62f, 0.50f, 1.00f),
        new(1.00f, 0.72f, 0.30f),
        new(1.00f, 0.40f, 0.46f),
    ];
    private static readonly Vector3 Frightened = new(1.0f, 0.88f, 0.64f);
    private static readonly Vector3 Deep = new(0.03f, 0.16f, 0.28f);

    public static ComponentDefinition<StressConfigComponent> Config => StressConfigComponent.Definition;
    public static ComponentDefinition<StressAssetsComponent> Assets => StressAssetsComponent.Definition;
    public static ComponentDefinition<StressBoidComponent> Boid => StressBoidComponent.Definition;

    public static ResourceDefinition Pointer { get; } = ResourceDefinition.Define(
        "stress.Pointer",
        ComponentSchema.Create(
            ("state", FieldSchema.EnumOf("none", "gather", "scatter")),
            ("at", FieldSchema.Vec2f)));

    private static readonly int PtrStateOff = Pointer.Schema.GetField("state").WordOffset;
    private static readonly int PtrAtOff = Pointer.Schema.GetField("at").WordOffset;

    private sealed class StressState
    {
        public required Func<RenderViews?> Views { get; init; }
        public required Func<double?> Now { get; init; }
        public readonly float[] Grid = new float[Rows * Columns * CellStride];
        public int BuiltTier = -1;
        public float LureX;
        public float LureY;
        public bool Scatters;
        public double? Began;
        public double? Last;
        public double FrameMs;
        public double StepMs;
    }

    private static readonly ObjectResourceDefinition<StressState> StateRes =
        ResourceDefinition.DefineObject<StressState>("stress.State", state: false, threadSafe: true);

    private static double Smooth(double shown, double ms) => shown == 0.0 ? ms : shown + (ms - shown) * 0.05;

    private static float Trait(uint index, uint salt)
    {
        unchecked
        {
            var t = ((index + 1u) * 0x9e3779b1u) ^ ((salt + 1u) * 0x85ebca6bu);
            t = (t ^ (t >> 15)) * 0x2c1b3c6du;
            t = (t ^ (t >> 12)) * 0x297a2d39u;
            return (t ^ (t >> 15)) * (1.0f / 4294967296.0f);
        }
    }

    private static readonly SystemDefinition InputSystem = SystemDefinition.Define(
        "stress.input",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(HostInputPlugin.InputFrame),
            ["state"] = SystemParam.ResMut(StateRes),
            ["pointer"] = SystemParam.ResMut(Pointer),
            ["configs"] = SystemParam.Query([QueryTerm.Write(Config)]),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<StressState>("state");
            var now = state.Now();
            if (now.HasValue)
            {
                if (state.Last.HasValue)
                    state.FrameMs = Smooth(state.FrameMs, now.Value - state.Last.Value);
                state.Last = state.Began = now.Value;
            }

            var input = ctx.Resource<InputFrameStore>("input");
            var events = input.Events;
            var ptrWords = ctx.ResourceWords("pointer");

            for (var i = 0; i < events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                var ev = events[i];
                if (ev is KeyInputEvent { Phase: KeyPhase.Down } ke && ke.Code is "ArrowUp" or "ArrowDown")
                {
                    var delta = ke.Code == "ArrowUp" ? 1 : -1;
                    ctx.Query("configs").ForEach((_, row) =>
                    {
                        var cfg = row.Get(Config);
                        cfg.Tier = (uint)Math.Clamp((int)cfg.Tier + delta, 0, TierNames.Length - 1);
                        row.Set(Config, in cfg);
                    });
                }
                else if (ev is FocusInputEvent { Focused: false })
                {
                    ptrWords[PtrStateOff] = 0u;
                }
                else if (ev is PointerInputEvent pe)
                {
                    var rv = state.Views();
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
                    ptrWords[PtrStateOff] = pe.Buttons != 0 ? 2u : 1u;
                    ptrWords[PtrAtOff] = BitConverter.SingleToUInt32Bits((float)((((pe.X - vx) / vw) * 2.0 - 1.0) / p[0] + t[3]));
                    ptrWords[PtrAtOff + 1] = BitConverter.SingleToUInt32Bits((float)((1.0 - ((pe.Y - vy) / vh) * 2.0) / p[5] + t[7]));
                }
            }
        });

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "stress.populate",
        on: CoreSchedules.Update,
        before: ["stress.sense"],
        pinned: true,
        paramsMap: new()
        {
            ["state"] = SystemParam.Res(StateRes),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Config), QueryTerm.Read(Assets)]),
            ["boids"] = SystemParam.Query([QueryTerm.Read(Boid)]),
            ["w"] = SystemParam.World(),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<StressState>("state");
            var targetTier = -1;
            uint texture = 0u;

            ctx.Query("configs").ForEach((_, row) =>
            {
                if (targetTier >= 0) return;
                targetTier = Math.Clamp((int)row.Get(Config).Tier, 0, TierNames.Length - 1);
                texture = row.Get(Assets).Creatures.Value;
            });

            if (targetTier < 0 || targetTier == state.BuiltTier) return;

            var w = ctx.World;
            var doomed = new List<Entity>();
            ctx.Query("boids").ForEachChunk((chunk, from, to) =>
            {
                var ents = chunk.Entities;
                for (var i = from; i < to; i++) doomed.Add(ents[i]);
            });
            for (var i = 0; i < doomed.Count; i++)
            {
                if (w.Alive(doomed[i])) w.Despawn(doomed[i]);
            }

            var count = SpriteCounts[targetTier];
            var sizeScale = targetTier switch
            {
                0 => 1.0f,
                1 => 0.42f,
                2 => 0.25f,
                _ => 0.17f,
            };

            for (uint i = 0; i < (uint)count; i++)
            {
                var depth = Trait(i, 2u);
                var pick = Trait(i, 3u);
                var angle = Trait(i, 4u) * MathF.Tau;
                var around = Trait(i, 0u) * MathF.Tau;
                var outR = 0.92f * MathF.Sqrt(Trait(i, 1u));
                var species = pick < 0.42f ? 0u : pick < 0.68f ? 3u : pick < 0.86f ? 1u : 2u;
                // Layers 1..3 ("deep", "mid", "surface") all sort dynamically along -Y; layer 0 holds backdrop water.
                var layer = 1u + (uint)Math.Min(2, (int)(depth * 3.0f));
                var sortGroupOrder = (int)(i % SortGroupCount);
                var size = (0.18f + 0.22f * depth) * sizeScale;

                var sprite = SpriteRow.Default;
                sprite.Texture = texture;
                sprite.Size = new Vector2(size);
                sprite.Rect = new Vector4(0f, species * 0.25f, 0.25f, 0.25f);

                w.Spawn(
                    CoreComponents.Transform.Init(TransformData.Identity with
                    {
                        Translation = new Vector3(
                            MathF.Cos(around) * outR * ReachX,
                            MathF.Sin(around) * outR * ReachY,
                            depth),
                    }),
                    SpriteComponents.Sorting.Init(("layer", layer), ("order", sortGroupOrder)),
                    SpriteComponents.Sprite.Init(in sprite),
                    Boid.Init(new StressBoidComponent
                    {
                        Velocity = new Vector2(MathF.Cos(angle), MathF.Sin(angle)),
                        Depth = depth,
                        Stroke = Trait(i, 5u) * 4.0f,
                        Species = species,
                        Index = i,
                    }));
            }

            state.BuiltTier = targetTier;
        });

    private static readonly SystemDefinition SenseSystem = SystemDefinition.Define(
        "stress.sense",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["state"] = SystemParam.ResMut(StateRes),
            ["pointer"] = SystemParam.Res(Pointer),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["boids"] = SystemParam.Query([QueryTerm.Read(Boid), QueryTerm.Read(CoreComponents.Transform)]),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<StressState>("state");
            var t = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            var ptrWords = ctx.ReadResourceWords("pointer");
            var ptrState = ptrWords[PtrStateOff];
            if (ptrState == 0u)
            {
                state.Scatters = (t % 9.0f) > 8.4f;
                state.LureX = 11.5f * MathF.Sin(t * 0.23f);
                state.LureY = 4.6f * MathF.Sin(t * 0.37f + 0.9f);
            }
            else
            {
                state.Scatters = ptrState == 2u;
                state.LureX = BitConverter.UInt32BitsToSingle(ptrWords[PtrAtOff]);
                state.LureY = BitConverter.UInt32BitsToSingle(ptrWords[PtrAtOff + 1]);
            }

            var grid = state.Grid;
            Array.Clear(grid, 0, grid.Length);

            ctx.Query("boids").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Boid, out var bCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var tCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var vel = bCol.Get<StressBoidComponent>(i).Velocity;
                    var pos = tCol.Get<TransformData>(i).Translation;
                    var cx = Math.Clamp((int)((pos.X + ReachX) * InvCellX), 0, Columns - 1);
                    var cy = Math.Clamp((int)((pos.Y + ReachY) * InvCellY), 0, Rows - 1);
                    var at = (cy * Columns + cx) * CellStride;
                    grid[at] += 1.0f;
                    grid[at + 1] += vel.X;
                    grid[at + 2] += vel.Y;
                }
            });
        });

    private static readonly SystemDefinition SimSystem = SystemDefinition.Define(
        "stress.sim",
        on: CoreSchedules.Update,
        after: ["stress.sense"],
        paramsMap: new()
        {
            ["state"] = SystemParam.Res(StateRes),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["boids"] = SystemParam.ParallelQuery(
                [QueryTerm.Write(Boid), QueryTerm.Write(CoreComponents.Transform), QueryTerm.Write(SpriteComponents.Sprite)],
                slicePartitions: 16),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<StressState>("state");
            var tier = Math.Clamp(state.BuiltTier, 0, TierNames.Length - 1);
            var timeWords = ctx.ReadResourceWords("time");
            var dt = MathF.Min(BitConverter.UInt32BitsToSingle(timeWords[0]), 1.0f / 30.0f);
            var lureX = state.LureX;
            var lureY = state.LureY;
            var scatters = state.Scatters;
            var grid = state.Grid;
            var crowd = (SpriteCounts[tier] / (float)(Columns * Rows)) * 2.8f + 1.0f;
            var invCrowd = 1.0f / crowd;

            ctx.Query("boids").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Boid, out var bCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var tCol) ||
                    !chunk.TryGetColumn(SpriteComponents.Sprite, out var sCol))
                {
                    return;
                }

                for (var i = from; i < to; i++)
                {
                    var boid = bCol.Get<StressBoidComponent>(i);
                    var tx = tCol.Get<TransformData>(i);
                    var sp = sCol.Get<SpriteRow>(i);

                    var vx = boid.Velocity.X;
                    var vy = boid.Velocity.Y;
                    var px = tx.Translation.X;
                    var py = tx.Translation.Y;
                    var depth = boid.Depth;
                    var idx = boid.Index;
                    var nerve = (idx * 0.618034f) % 1.0f;

                    var cx = Math.Clamp((int)((px + ReachX) * InvCellX), 1, Columns - 2);
                    var cy = Math.Clamp((int)((py + ReachY) * InvCellY), 1, Rows - 2);
                    var cAt = (cy * Columns + cx) * CellStride;
                    var near = grid[cAt];
                    var slopeX = (grid[cAt + CellStride] - grid[cAt - CellStride]) * invCrowd;
                    var slopeY = (grid[cAt + Columns * CellStride] - grid[cAt - Columns * CellStride]) * invCrowd;

                    var press = near > crowd ? -8.5f : 2.0f;
                    var ax = press * slopeX;
                    var ay = press * slopeY;

                    var fright = boid.Fright * (1.0f - 1.1f * dt);
                    if (near > 0.5f)
                    {
                        var invNear = 1.0f / near;
                        var calm = 2.2f * (1.0f - 0.75f * boid.Fright);
                        ax += (grid[cAt + 1] * invNear - vx) * calm;
                        ay += (grid[cAt + 2] * invNear - vy) * calm;
                    }

                    var dx = lureX - px;
                    var dy = lureY - py;
                    var distSq = dx * dx + dy * dy;
                    var dist = MathF.Sqrt(distSq) + 1e-3f;
                    var ux = dx / dist;
                    var uy = dy / dist;

                    if (scatters)
                    {
                        var dr = dist * (1.0f / 7.0f);
                        var force = MathF.Exp(-(dr * dr)) * (0.4f + nerve);
                        ax -= ux * force * 56.0f;
                        ay -= uy * force * 56.0f;
                        fright = MathF.Max(fright, MathF.Min(1.0f, force * 1.5f));
                    }
                    else
                    {
                        var pull = 7.5f * MathF.Min(1.0f, dist * 0.35f) * (1.0f - 0.65f * fright);
                        var dr = dist * 0.16f;
                        var swirl = 6.2f * MathF.Exp(-(dr * dr));
                        ax += ux * pull - uy * swirl;
                        ay += uy * pull + ux * swirl;
                    }

                    var rx = px * (1.0f / ReachX);
                    var ry = py * (1.0f / ReachY);
                    var rSq = rx * rx + ry * ry;
                    if (rSq > 0.92f)
                    {
                        var push = (rSq - 0.92f) * 48.0f;
                        ax -= rx * push;
                        ay -= ry * push;
                    }

                    vx += ax * dt;
                    vy += ay * dt;
                    var speed = MathF.Sqrt(vx * vx + vy * vy) + 1e-5f;
                    var maxSpeed = (2.8f + 3.0f * depth) * (1.0f + 1.4f * fright);
                    var kept = Math.Clamp(speed, 0.75f, maxSpeed);
                    var invS = kept / speed;
                    vx *= invS;
                    vy *= invS;
                    px += vx * dt;
                    py += vy * dt;

                    var stroke = (boid.Stroke + (3.2f + 2.4f * kept) * dt) % 4.0f;
                    boid.Velocity = new Vector2(vx, vy);
                    boid.Fright = fright;
                    boid.Stroke = stroke;
                    bCol.Set(i, in boid);

                    var cos = vx / kept;
                    var rz = MathF.Sqrt(MathF.Max(0f, (1.0f - cos) * 0.5f)) * (vy < 0f ? -1.0f : 1.0f);
                    var rw = MathF.Sqrt(MathF.Max(0f, (1.0f + cos) * 0.5f));
                    tCol.Set(i, tx with
                    {
                        Translation = new Vector3(px, py, tx.Translation.Z),
                        Rotation = new Vector4(0f, 0f, rz, rw),
                    });

                    var tint = Tints[boid.Species & 3u];
                    var light = 0.28f + 0.72f * depth;
                    var glow = 0.78f + 0.42f / (1.0f + distSq * 0.04f) + 0.02f * py;
                    var own = Vector3.Lerp(tint, Frightened, fright);
                    var rgb = Vector3.Max(Vector3.Zero, Vector3.Lerp(Deep, own, light) * glow);
                    sp.Color = new Vector4(rgb, 0.58f + 0.42f * depth);
                    sp.Rect = new Vector4((int)stroke * 0.25f, boid.Species * 0.25f, 0.25f, 0.25f);
                    sCol.Set(i, in sp);
                }
            });
        });

    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "stress.hud",
        on: CoreSchedules.PostUpdate,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["state"] = SystemParam.Res(StateRes),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Config)]),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<StressState>("state");
            ctx.Query("configs").ForEach((_, row) =>
            {
                var tier = Math.Clamp((int)row.Get(Config).Tier, 0, TierNames.Length - 1);
                var times = state.FrameMs > 0.0
                    ? string.Create(CultureInfo.InvariantCulture, $" | frame {state.FrameMs:F1} ms | step {state.StepMs:F1} ms")
                    : string.Empty;
                var msg = string.Create(
                    CultureInfo.InvariantCulture,
                    $"tier {tier} ({TierNames[tier]}) | {SpriteCounts[tier]:N0} sprites | 4 layers | {SortGroupCount} sort orders{times}");
                ctx.Screen.Print(msg, new ScreenPrintOptions
                {
                    Key = "stress.tier",
                    Duration = Optional<double?>.Some(0.0),
                });
                ctx.Screen.Print("Move: gather | Press: scatter | Up/Down: tier", new ScreenPrintOptions
                {
                    Key = "stress.keys",
                    Duration = Optional<double?>.Some(0.0),
                    Color = new ScreenColor(0.60f, 0.85f, 0.88f),
                });
            });
        });

    /// <summary>
    /// Extreme 2D sprite stress template: scales from 2,000 to 500,000 sprites across 4 Sorting Layers,
    /// 8 Sort Group order clusters per layer, dynamic Y-axis SortKey sorting, and a 16-partition
    /// parallel spatial-hash boids/vortex simulation.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "stress.sprites",
        requires: [RenderPlugins.Default, HostInputPlugin.Instance],
        register:
        [
            Config, Assets, Boid, Pointer, StateRes,
            InputSystem, PopulateSystem, SenseSystem, SimSystem, HudSystem,
        ],
        startSync: static (ctx, _) =>
        {
            var state = new StressState
            {
                Views = () => ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource),
                Now = () => ctx.Host.Now(),
            };
            ctx.World.InsertObjectResource(StateRes, state);
            ctx.OnStep(() =>
            {
                if (!state.Began.HasValue) return;
                state.StepMs = Smooth(state.StepMs, (ctx.Host.Now() ?? state.Began.Value) - state.Began.Value);
                state.Began = null;
            });
        });
}
