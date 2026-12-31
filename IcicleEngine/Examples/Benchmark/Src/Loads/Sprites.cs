using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Icicle.Core;
using Icicle.Render;

/// <summary>Declarative texture handle baked with the scene.</summary>
[IcicleComponent("stress.sprites.Assets")]
public partial struct SpriteAssets
{
    [IcicleField(AssetKind = "icicle.texture")]
    public AssetHandle Creatures;
}

/// <summary>Per-sprite boids/vortex simulation state.</summary>
[IcicleComponent("stress.sprites.Boid")]
public partial struct Boid
{
    public Vector2 Velocity;
    public float Depth;
    public float Stroke;
    public float Fright;
    public uint Species;
    public uint Index;
}

public enum PointerMode
{
    None,
    Gather,
    Scatter,
}

/// <summary>What the pointer does to the swarms, and where.</summary>
[IcicleResource("stress.sprites.Pointer")]
public partial struct SwarmPointer
{
    public PointerMode State;
    public float X;
    public float Y;
}

/// <summary>Up to half a million sprites that swim as swarms, sorted by layer and height every frame.</summary>
public static class SpritesLoad
{
    private const int Columns = 48;
    private const int Rows = 28;
    private const int CellStride = 3; // density, sumVx, sumVy
    private const float ReachX = 20.5f;
    private const float ReachY = 11.2f;
    private const float InvCellX = Columns / (2.0f * ReachX);
    private const float InvCellY = Rows / (2.0f * ReachY);
    private const int SortGroupCount = 8;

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

    private sealed class State : IResource<State>
    {
        public static ResourceDefinition<State> Definition { get; } = ResourceDefinition.DefineObject<State>("stress.sprites.State", state: false, threadSafe: true);

        public readonly float[] Grid = new float[Rows * Columns * CellStride];
        public float LureX;
        public float LureY;
        public bool Scatters;
    }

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

    /// <summary>The swarms gather at the pointer, and flee from it while a button is down.</summary>
    private static readonly SystemDefinition PointSystem = SystemDefinition.Define(
        "stress.sprites.point",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        run: static (InputFrameStore input, RenderViews views, ResMut<SwarmPointer> pointer) =>
        {
            for (var i = 0; i < input.Events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                if (input.Events[i] is FocusInputEvent { Focused: false })
                {
                    pointer.Value = pointer.Value with { State = PointerMode.None };
                }
                else if (input.Events[i] is PointerInputEvent at &&
                    views.Views.FirstOrDefault(v => v.Window == at.Window) is { } view)
                {
                    var (vx, vy, vw, vh) = view.Viewport;
                    var (p, t) = (view.Projection, view.Transform);
                    pointer.Value = new SwarmPointer
                    {
                        State = at.Buttons != 0 ? PointerMode.Scatter : PointerMode.Gather,
                        X = (float)((((at.X - vx) / vw) * 2.0 - 1.0) / p[0] + t[3]),
                        Y = (float)((1.0 - ((at.Y - vy) / vh) * 2.0) / p[5] + t[7]),
                    };
                }
            }
        });

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "stress.sprites.populate",
        on: CoreSchedules.Update,
        before: ["stress.sprites.sense"],
        pinned: true,
        run: static (World world, Query<StressConfig, SpriteAssets> configs, Query<With<Boid>> boids) =>
        {
            if (!configs.TryFirst(out var config, out var assets) || config.Tier == world.Resource<Built>().Tier) return;
            var targetTier = (int)config.Tier;

            var doomed = new List<Entity>();
            foreach (var (entity, _) in boids) doomed.Add(entity);
            foreach (var entity in doomed)
            {
                if (world.Alive(entity)) world.Despawn(entity);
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
                var size = (0.18f + 0.22f * depth) * sizeScale;

                world.Spawn(
                    new Transform(new Vector3(SimMath.Cos(around) * outR * ReachX, SimMath.Sin(around) * outR * ReachY, depth)),
                    new Sorting { Layer = layer, Order = (int)(i % SortGroupCount) },
                    new Sprite { Texture = assets.Creatures, Size = new Vector2(size), Rect = new Vector4(0f, species * 0.25f, 0.25f, 0.25f) },
                    new Boid
                    {
                        Velocity = new Vector2(SimMath.Cos(angle), SimMath.Sin(angle)),
                        Depth = depth,
                        Stroke = Trait(i, 5u) * 4.0f,
                        Species = species,
                        Index = i,
                    });
            }

            world.SetResource(world.Resource<Built>() with { Tier = targetTier });
        });

    private static readonly SystemDefinition SenseSystem = SystemDefinition.Define(
        "stress.sprites.sense",
        on: CoreSchedules.Update,
        run: static (ResMut<State> written, SwarmPointer pointer, TimeData time, Query<Boid, Transform> boids) =>
        {
            var state = written.Value;
            var t = time.Elapsed;
            if (pointer.State == PointerMode.None)
            {
                state.Scatters = (t % 9.0f) > 8.4f;
                state.LureX = 11.5f * SimMath.Sin(t * 0.23f);
                state.LureY = 4.6f * SimMath.Sin(t * 0.37f + 0.9f);
            }
            else
            {
                state.Scatters = pointer.State == PointerMode.Scatter;
                state.LureX = pointer.X;
                state.LureY = pointer.Y;
            }

            var grid = state.Grid;
            Array.Clear(grid, 0, grid.Length);

            foreach (var (boid, transform) in boids)
            {
                var pos = transform.Translation;
                var cx = Math.Clamp((int)((pos.X + ReachX) * InvCellX), 0, Columns - 1);
                var cy = Math.Clamp((int)((pos.Y + ReachY) * InvCellY), 0, Rows - 1);
                var at = (cy * Columns + cx) * CellStride;
                grid[at] += 1.0f;
                grid[at + 1] += boid.Velocity.X;
                grid[at + 2] += boid.Velocity.Y;
            }
        });

    private static readonly SystemDefinition SimSystem = SystemDefinition.Define(
        "stress.sprites.sim",
        on: CoreSchedules.Update,
        after: ["stress.sprites.sense"],
        parallel: true,
        slicePartitions: 16,
        run: static (Query<Mut<Boid>, Mut<Transform>, Mut<Sprite>> boids, State state, Built built, TimeData time) =>
        {
            var tier = Math.Max(built.Tier, 0);
            var dt = MathF.Min(time.Dt, 1.0f / 30.0f);
            var lureX = state.LureX;
            var lureY = state.LureY;
            var scatters = state.Scatters;
            var grid = state.Grid;
            var crowd = (SpriteCounts[tier] / (float)(Columns * Rows)) * 2.8f + 1.0f;
            var invCrowd = 1.0f / crowd;

            foreach (var (row, transform, sprite) in boids)
            {
                var boid = row.Value;
                var tx = transform.Value;
                var sp = sprite.Value;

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
                    var force = SimMath.Exp(-(dr * dr)) * (0.4f + nerve);
                    ax -= ux * force * 56.0f;
                    ay -= uy * force * 56.0f;
                    fright = MathF.Max(fright, MathF.Min(1.0f, force * 1.5f));
                }
                else
                {
                    var pull = 7.5f * MathF.Min(1.0f, dist * 0.35f) * (1.0f - 0.65f * fright);
                    var dr = dist * 0.16f;
                    var swirl = 6.2f * SimMath.Exp(-(dr * dr));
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
                row.Value = boid;

                var cos = vx / kept;
                var rz = MathF.Sqrt(MathF.Max(0f, (1.0f - cos) * 0.5f)) * (vy < 0f ? -1.0f : 1.0f);
                var rw = MathF.Sqrt(MathF.Max(0f, (1.0f + cos) * 0.5f));
                transform.Value = tx with
                {
                    Translation = new Vector3(px, py, tx.Translation.Z),
                    Rotation = new Quaternion(0f, 0f, rz, rw),
                };

                var tint = Tints[boid.Species & 3u];
                var light = 0.28f + 0.72f * depth;
                var glow = 0.78f + 0.42f / (1.0f + distSq * 0.04f) + 0.02f * py;
                var own = SimMath.Lerp(tint, Frightened, fright);
                var rgb = Vector3.Max(Vector3.Zero, SimMath.Lerp(Deep, own, light) * glow);
                sp.Color = new Vector4(rgb, 0.58f + 0.42f * depth);
                sp.Rect = new Vector4((int)stroke * 0.25f, boid.Species * 0.25f, 0.25f, 0.25f);
                sprite.Value = sp;
            }
        });

    public static readonly Load Load = new()
    {
        Title = "Sprites",
        Scene = "icicle.scene:r2a4756fy5",
        Asks = static (_, tier) => $"{SpriteCounts[tier]:N0} sprites | 4 layers | {SortGroupCount} sort orders | the pointer gathers them, a press scatters them",
        Reset = static world => world.SetResource(new State()),
        Entries = [SpriteAssets.Definition, Boid.Definition, SwarmPointer.Definition, State.Definition, PointSystem, PopulateSystem, SenseSystem, SimSystem],
    };
}
