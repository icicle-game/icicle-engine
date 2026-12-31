using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Render;

/// <summary>How many characters fill the plaza, what each is and the Animation Clips it moves by.</summary>
[IcicleComponent("crowd.Crowd")]
public partial struct Crowd
{
    public uint Count = 80;
    [IcicleField(AssetKind = "icicle.scene")] public AssetHandle Character;
    [IcicleField(AssetKind = "icicle.animationClip")] public AssetHandle Walk;
    [IcicleField(AssetKind = "icicle.animationClip")] public AssetHandle Run;
    [IcicleField(AssetKind = "icicle.animationClip")] public AssetHandle Dance;
}

/// <summary>What the characters wear: the model's own Materials, and what each may be swapped for.</summary>
[IcicleComponent("crowd.Wardrobe")]
public partial struct Wardrobe
{
    [IcicleField(AssetKind = "icicle.material")] public InlineArray4<AssetHandle> From;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray5<AssetHandle> Skins;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray8<AssetHandle> Tops;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray4<AssetHandle> Bottoms;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray5<AssetHandle> Hair;
}

public enum AgentAct
{
    Stroll,
    Run,
    Enter,
    Dance,
}

/// <summary>A character and what it is up to, its place and goal on the ground in meters.</summary>
[IcicleComponent("crowd.Agent")]
public partial struct Agent
{
    public uint Index;
    public uint Seed;
    public AgentAct Act;
    public Vector2 At;
    public Vector2 Goal;
    public float Heading;
    public float Speed;
    public float Left;
    public float Phase;
    public float Dancing;
}

/// <summary>Something round that characters walk around.</summary>
[IcicleComponent("crowd.Obstacle")]
public partial struct Obstacle
{
    public float Radius = 1f;
}

/// <summary>Swings the Camera about <see cref="Target"/>, looking at it.</summary>
[IcicleComponent("crowd.Orbit")]
public partial struct Orbit
{
    public Vector3 Target;
    public float Distance = 17f;
    public float Height = 8f;
    public float Swing = 0.35f;
    public float Seconds = 40f;
}

/// <summary>An <see cref="Agent"/> in doubles, which a Step works in and rounds at its end.</summary>
public struct Walker
{
    public uint Index;
    public uint Seed;
    public AgentAct Act;
    public double AtX;
    public double AtZ;
    public double GoalX;
    public double GoalZ;
    public double Heading;
    public double Speed;
    public double Left;
    public double Phase;
    public double Dancing;

    public Walker(in Agent agent)
    {
        (Index, Seed, Act) = (agent.Index, agent.Seed, agent.Act);
        (AtX, AtZ, GoalX, GoalZ) = (agent.At.X, agent.At.Y, agent.Goal.X, agent.Goal.Y);
        (Heading, Speed, Left, Phase, Dancing) = (agent.Heading, agent.Speed, agent.Left, agent.Phase, agent.Dancing);
    }

    public readonly Agent ToAgent() => new()
    {
        Index = Index,
        Seed = Seed,
        Act = Act,
        At = new Vector2((float)AtX, (float)AtZ),
        Goal = new Vector2((float)GoalX, (float)GoalZ),
        Heading = (float)Heading,
        Speed = (float)Speed,
        Left = (float)Left,
        Phase = (float)Phase,
        Dancing = (float)Dancing,
    };
}

/// <summary>The times the overlay shows, and lists that every Step fills anew.</summary>
public sealed class Stage(Func<double> now) : IResource<Stage>
{
    public static ResourceDefinition<Stage> Definition { get; } = ResourceDefinition.DefineObject<Stage>("crowd.Stage", state: false);

    public Func<double> Now { get; } = now;
    public double Began = now();
    public double Frame;
    public double Step;
    public double ShownAt;
    public string Shown = string.Empty;
    public readonly List<Walker> Walkers = [];
    public readonly List<(double X, double Z)> Before = [];
    public readonly List<(double X, double Z, double Radius)> Blocks = [];
    public readonly HashSet<uint> There = [];
}

public static class Game
{
    private const int Fewest = 10;
    private const int Most = 300;
    private const int Joints = 60;
    private const double WalkSeconds = 1.05;
    private const double WalkSpeed = 1.33;
    private const double RunSeconds = 0.7;
    private const double RunSpeed = 3.7;
    private const double DanceSeconds = 4.0;
    private const double Inner = 8.3;
    private const double Outer = 16.5;
    private const double Room = 1.2;
    private const double Touch = 0.5;
    private const double Golden = 2.399963;

    private static double Toward(double x, double to, double by) => x + Math.Clamp(to - x, -by, by);
    private static double Hypot(double dx, double dz) => Math.Sqrt(dx * dx + dz * dz);
    private static (double X, double Z) Polar(double r, double angle) => (r * SimMath.Sin(angle), r * SimMath.Cos(angle));
    private static (double X, double Z) PlaceOf(uint index) => Polar(0.78 * Math.Sqrt(index + 0.6), index * Golden);

    private static void Choose(ref Walker a)
    {
        var pick = a.Act == AgentAct.Dance ? 0.4 * Mulberry32.NextDouble(ref a.Seed) : Mulberry32.NextDouble(ref a.Seed);
        var angle = SimMath.Atan2(a.AtX, a.AtZ);
        var side = Mulberry32.NextDouble(ref a.Seed) < 0.5 ? -1.0 : 1.0;
        a.Left = 25.0;
        if (pick > 0.66)
        {
            a.Act = AgentAct.Enter;
            (a.GoalX, a.GoalZ) = PlaceOf(a.Index);
        }
        else if (pick > 0.42)
        {
            a.Act = AgentAct.Run;
            (a.GoalX, a.GoalZ) = Polar(Outer - 2.5 * Mulberry32.NextDouble(ref a.Seed), angle + side * (0.7 + 0.5 * Mulberry32.NextDouble(ref a.Seed)));
        }
        else
        {
            a.Act = AgentAct.Stroll;
            var r = Inner + (Outer - Inner) * Mulberry32.NextDouble(ref a.Seed);
            (a.GoalX, a.GoalZ) = Polar(r, angle + side * (0.35 + 0.65 * Mulberry32.NextDouble(ref a.Seed)));
        }
    }

    private static Agent Newcomer(uint index)
    {
        var (px, pz) = PlaceOf(index);
        var a = new Walker
        {
            Index = index,
            Seed = unchecked((index + 1u) * 0x9e3779b1u),
            Act = AgentAct.Stroll,
            AtX = px,
            AtZ = pz,
        };
        a.Phase = Mulberry32.NextDouble(ref a.Seed);
        if (index % 3u == 0u)
        {
            a.Act = AgentAct.Dance;
            a.Dancing = 1.0;
            a.Heading = 0.9 * (Mulberry32.NextDouble(ref a.Seed) - 0.5);
            a.Left = 3.0 + 14.0 * Mulberry32.NextDouble(ref a.Seed);
        }
        else
        {
            var r = Inner + (Outer - Inner) * ((index * 0.618034) % 1.0);
            (a.AtX, a.AtZ) = Polar(r, index * Golden);
            Choose(ref a);
            a.Speed = a.Act == AgentAct.Run ? RunSpeed : WalkSpeed;
            a.Heading = SimMath.Atan2(a.GoalX - a.AtX, a.GoalZ - a.AtZ);
        }
        return a.ToAgent();
    }

    private static void Avoid(in Walker a, ref double pushX, ref double pushZ, double dx, double dz, double room)
    {
        var gap = Hypot(dx, dz);
        if (gap == 0.0) gap = 1e-3;
        if (gap > room) return;
        var k = ((room - gap) / room) * (1.5 + a.Speed);
        var nx = dx / gap;
        var nz = dz / gap;
        var ahead = -(nx * SimMath.Sin(a.Heading) + nz * SimMath.Cos(a.Heading));
        var aside = 0.9 * Math.Max(ahead, 0.0);
        pushX += k * (nx + aside * nz);
        pushZ += k * (nz - aside * nx);
    }

    private static readonly SystemDefinition KeysSystem = SystemDefinition.Define(
        "crowd.keys",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        run: static (InputFrameStore input, Stage stage, Query<Mut<Crowd>> crowds) =>
        {
            var now = stage.Now();
            stage.Frame += (now - stage.Began - stage.Frame) * 0.1;
            stage.Began = now;
            var change = 0;
            for (var i = 0; i < input.Events.Count; i++)
            {
                if (input.IsConsumed(i) || input.Events[i] is not KeyInputEvent { Phase: KeyPhase.Down } key) continue;
                if (key.Code is "ArrowUp" or "Equal" or "NumpadAdd") change += 10;
                if (key.Code is "ArrowDown" or "Minus" or "NumpadSubtract") change -= 10;
            }
            if (change == 0) return;
            foreach (Mut<Crowd> crowd in crowds)
                crowd.Value = crowd.Value with { Count = (uint)Math.Clamp((int)crowd.Value.Count + change, Fewest, Most) };
        });

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "crowd.populate",
        on: CoreSchedules.First,
        after: ["crowd.keys"],
        edit: EditPolicy.Skip,
        run: static (Stage stage, Commands commands, Query<Crowd> crowds, Query<Agent> agents) =>
        {
            foreach (Crowd crowd in crowds)
            {
                stage.There.Clear();
                foreach (var (entity, agent) in agents)
                {
                    if (agent.Index < crowd.Count) stage.There.Add(agent.Index);
                    else commands.Despawn(entity);
                }
                for (uint index = 0; index < crowd.Count; index++)
                {
                    if (!stage.There.Contains(index))
                        commands.Spawn(Newcomer(index), new Transform(), new SceneInstance { Scene = crowd.Character }, new AnimationPlayer());
                }
            }
        });

    private static readonly SystemDefinition WanderSystem = SystemDefinition.Define(
        "crowd.wander",
        on: CoreSchedules.Update,
        run: static (TimeData time, Stage stage, Query<Mut<Agent>> agents, Query<Obstacle, Transform> obstacles) =>
        {
            double dt = time.Dt;
            stage.Walkers.Clear();
            stage.Before.Clear();
            stage.Blocks.Clear();
            foreach (Mut<Agent> agent in agents)
            {
                var walker = new Walker(agent.Value);
                stage.Walkers.Add(walker);
                stage.Before.Add((walker.AtX, walker.AtZ));
            }
            foreach (var (obstacle, at) in obstacles) stage.Blocks.Add((at.Translation.X, at.Translation.Z, obstacle.Radius));
            var all = CollectionsMarshal.AsSpan(stage.Walkers);
            var before = CollectionsMarshal.AsSpan(stage.Before);

            for (var i = 0; i < all.Length; i++)
            {
                ref var a = ref all[i];
                a.Left -= dt;
                var dx = a.GoalX - a.AtX;
                var dz = a.GoalZ - a.AtZ;
                var far = Hypot(dx, dz);
                if (far == 0.0) far = 1e-3;

                if (a.Act == AgentAct.Enter && far < 0.4)
                {
                    a.Act = AgentAct.Dance;
                    a.Left = 8.0 + 12.0 * Mulberry32.NextDouble(ref a.Seed);
                    a.Heading = SimMath.Atan2(SimMath.Sin(a.Heading), SimMath.Cos(a.Heading));
                }
                else if (a.Left <= 0.0 || (a.Act != AgentAct.Dance && far < 0.6))
                {
                    Choose(ref a);
                }

                a.Dancing = Toward(a.Dancing, a.Act == AgentAct.Dance ? 1.0 : 0.0, dt / 0.6);
                if (a.Act == AgentAct.Dance)
                {
                    a.Speed = Toward(a.Speed, 0.0, 4.0 * dt);
                    a.Heading = Toward(a.Heading, 0.9 * (((a.Index * 0.618034) % 1.0) - 0.5), 2.0 * dt);
                    continue;
                }

                double pushX = 0.0, pushZ = 0.0;
                var x = a.AtX;
                var z = a.AtZ;
                // shortcut: every pair is looked at; a grid is worth it past a thousand characters.
                for (var j = 0; j < before.Length; j++)
                {
                    if (j != i) Avoid(in a, ref pushX, ref pushZ, x - before[j].X, z - before[j].Z, Room);
                }
                foreach (var (blockX, blockZ, radius) in stage.Blocks) Avoid(in a, ref pushX, ref pushZ, x - blockX, z - blockZ, radius + 0.9);

                var pace = (a.Act == AgentAct.Run ? RunSpeed : WalkSpeed) * (0.88 + 0.24 * ((a.Index * 0.39) % 1.0));
                var want = pace * Math.Clamp(0.35 + far, 0.0, 1.0);
                var vx = (dx / far) * want + pushX;
                var vz = (dz / far) * want + pushZ;
                var turn = SimMath.Atan2(vx, vz) - a.Heading;
                var shortTurn = SimMath.Atan2(SimMath.Sin(turn), SimMath.Cos(turn));
                a.Heading += Toward(0.0, shortTurn, 3.5 * dt);
                var speed = Math.Min(Hypot(vx, vz), pace) * Math.Clamp(1.2 - Math.Abs(shortTurn) / 1.6, 0.0, 1.0);
                a.Speed = Toward(a.Speed, speed, 3.0 * dt);
                a.AtX = x + SimMath.Sin(a.Heading) * a.Speed * dt;
                a.AtZ = z + SimMath.Cos(a.Heading) * a.Speed * dt;
                var run = Math.Clamp((a.Speed - WalkSpeed) / (RunSpeed - WalkSpeed), 0.0, 1.0);
                var walking = a.Speed / WalkSpeed / WalkSeconds;
                var running = a.Speed / RunSpeed / RunSeconds;
                a.Phase += (walking + (running - walking) * run) * dt;
                a.Phase -= Math.Floor(a.Phase);
            }

            // Two that touch part; one that dances is moved only by another that does.
            for (var i = 0; i < all.Length; i++)
            {
                ref var a = ref all[i];
                for (var j = i + 1; j < all.Length; j++)
                {
                    ref var b = ref all[j];
                    var dx = b.AtX - a.AtX;
                    var dz = b.AtZ - a.AtZ;
                    var gap = Hypot(dx, dz);
                    if (gap == 0.0) gap = 1e-3;
                    if (gap >= Touch) continue;
                    var still = a.Act == AgentAct.Dance;
                    var other = b.Act == AgentAct.Dance;
                    var share = still == other ? 0.5 : still ? 0.0 : 1.0;
                    var k = (Touch - gap) / gap;
                    a.AtX -= dx * k * share;
                    a.AtZ -= dz * k * share;
                    b.AtX += dx * k * (1.0 - share);
                    b.AtZ += dz * k * (1.0 - share);
                }
            }

            var next = 0;
            foreach (Mut<Agent> agent in agents) agent.Value = all[next++].ToAgent();
        });

    private static readonly SystemDefinition AnimateSystem = SystemDefinition.Define(
        "crowd.animate",
        on: CoreSchedules.Update,
        after: ["crowd.wander"],
        parallel: true,
        run: static (TimeData time, Query<Agent, Mut<Transform>, Mut<AnimationPlayer>> agents, Query<Crowd> crowds) =>
        {
            foreach (Crowd crowd in crowds)
            {
                foreach (var (agent, at, player) in agents)
                {
                    at.Value = new Transform(
                        new Vector3(agent.At.X, 0f, agent.At.Y),
                        SimMath.AxisAngle(Vector3.UnitY, agent.Heading),
                        new Vector3((float)(0.94 + 0.12 * ((agent.Index * 0.7549) % 1.0))));

                    var running = Math.Clamp((agent.Speed - WalkSpeed * 1.15) / (RunSpeed * 0.8 - WalkSpeed * 1.15), 0.0, 1.0);
                    var gait = 1.0 - agent.Dancing;
                    var beat = (double)time.Elapsed + agent.Index % 4u;
                    // The time of each clip follows the character's own steps, so the player does not advance it.
                    var playing = new AnimationPlayer { Speed = default };
                    playing.Clip[0] = crowd.Walk;
                    playing.Clip[1] = crowd.Run;
                    playing.Clip[2] = crowd.Dance;
                    playing.Time[0] = (float)(agent.Phase * WalkSeconds);
                    playing.Time[1] = (float)(agent.Phase * RunSeconds);
                    playing.Time[2] = (float)(beat - Math.Floor(beat / DanceSeconds) * DanceSeconds);
                    playing.Weight[0] = (float)(gait * (1.0 - running));
                    playing.Weight[1] = (float)(gait * running);
                    playing.Weight[2] = agent.Dancing;
                    player.Value = playing;
                }
            }
        });

    private static readonly SystemDefinition DressSystem = SystemDefinition.Define(
        "crowd.dress",
        on: CoreSchedules.Update,
        run: static (Commands commands, Query<Wardrobe> wardrobes, Query<With<SkinnedMesh>, Without<MaterialOverrides>> bare, Query<ChildOf> parents, Query<Agent> agents) =>
        {
            foreach (Wardrobe wardrobe in wardrobes)
            {
                foreach (var (entity, _, _) in bare)
                {
                    var wearer = entity;
                    while (!agents.Has(wearer) && parents.TryGet(wearer, out var child)) wearer = child.Parent;
                    if (!agents.TryGet(wearer, out var agent)) continue;
                    var index = agent.Index;
                    var seed = unchecked((index + 7u) * 0x85ebca6bu);
                    AssetHandle Pick(ReadOnlySpan<AssetHandle> list) => list[(int)(Mulberry32.NextDouble(ref seed) * list.Length)];

                    var worn = new MaterialOverrides();
                    for (var i = 0; i < 4; i++) worn.From[i] = wardrobe.From[i];
                    worn.To[0] = Pick(wardrobe.Skins);
                    worn.To[1] = wardrobe.Tops[(int)(index % 8u)];
                    worn.To[2] = Pick(wardrobe.Bottoms);
                    worn.To[3] = Pick(wardrobe.Hair);
                    commands.Set(entity, worn);
                }
            }
        });

    private static readonly SystemDefinition OrbitSystem = SystemDefinition.Define(
        "crowd.orbit",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<Orbit, Mut<Transform>> cameras) =>
        {
            foreach (var (orbit, at) in cameras)
            {
                var angle = orbit.Swing * SimMath.Sin(((double)time.Elapsed / orbit.Seconds) * 2.0 * Math.PI);
                var (x, z) = Polar(orbit.Distance, angle);
                at.Value = at.Value with
                {
                    Translation = new Vector3((float)(orbit.Target.X + x), orbit.Target.Y + orbit.Height, (float)(orbit.Target.Z + z)),
                    Rotation = SimMath.AxisAngle(Vector3.UnitY, (float)angle) *
                        SimMath.AxisAngle(Vector3.UnitX, (float)-SimMath.Atan2(orbit.Height, orbit.Distance)),
                };
            }
        });

    private static readonly SystemDefinition OverlaySystem = SystemDefinition.Define(
        "crowd.overlay",
        on: CoreSchedules.Update,
        run: static (TimeData time, Stage stage, ScreenPrinter screen, Query<Crowd> crowds) =>
        {
            if (stage.Shown.Length == 0 || time.Elapsed >= stage.ShownAt + 0.25)
            {
                stage.ShownAt = time.Elapsed;
                var fps = stage.Frame > 0.0 ? (int)Math.Round(1000.0 / stage.Frame, MidpointRounding.AwayFromZero) : 0;
                stage.Shown = string.Create(CultureInfo.InvariantCulture, $"Frame {stage.Frame:F1} ms ({fps} fps), step {stage.Step:F1} ms");
            }
            void Show(string key, string text) => screen.Print(text, key: key, seconds: 0);
            foreach (Crowd crowd in crowds)
                Show("crowd.count", string.Create(CultureInfo.InvariantCulture, $"{crowd.Count} characters, {crowd.Count * Joints:N0} joints"));
            Show("crowd.times", stage.Shown);
            Show("crowd.keys", "Up and Down add and remove 10");
        });

    /// <summary>A plaza full of people who stroll, run and dance, each blending from one to the other.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "crowd",
        register:
        [
            Crowd.Definition, Wardrobe.Definition, Agent.Definition, Obstacle.Definition, Orbit.Definition, Stage.Definition,
            KeysSystem, PopulateSystem, WanderSystem, AnimateSystem, DressSystem, OrbitSystem, OverlaySystem,
        ],
        startSync: static (ctx, _) =>
        {
            var stage = new Stage(() => ctx.Host.Now() ?? 0.0);
            ctx.World.SetResource(stage);
            ctx.OnStep(() => stage.Step += (stage.Now() - stage.Began - stage.Step) * 0.1);
            ctx.World.SetResource(new Lighting(
                    [0.62f, 0.62f, 0.48f],
                    [3.3f, 2.65f, 1.95f],
                    [0.36f, 0.4f, 0.52f],
                    [0.2f, 0.16f, 0.13f]));
        });
}
