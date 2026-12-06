using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>How many characters fill the plaza, what each is and the Animation Clips it moves by.</summary>
[IcicleComponent("crowd.Crowd")]
public partial struct CrowdComponent
{
    [IcicleField(Default = 80u)]
    public uint Count;

    [IcicleField(AssetKind = "icicle.scene")]
    public AssetHandle Character;

    [IcicleField(AssetKind = "icicle.animationClip")]
    public AssetHandle Walk;

    [IcicleField(AssetKind = "icicle.animationClip")]
    public AssetHandle Run;

    [IcicleField(AssetKind = "icicle.animationClip")]
    public AssetHandle Dance;
}

/// <summary>Something round that characters walk around.</summary>
[IcicleComponent("crowd.Obstacle")]
public partial struct ObstacleComponent
{
    [IcicleField(Default = 1f)]
    public float Radius;
}

/// <summary>Swings the Camera about <c>target</c>, looking at it.</summary>
[IcicleComponent("crowd.Orbit")]
public partial struct CrowdOrbitComponent
{
    public Vector3 Target;

    [IcicleField(Default = 17f)]
    public float Distance;

    [IcicleField(Default = 8f)]
    public float Height;

    [IcicleField(Default = 0.35f)]
    public float Swing;

    [IcicleField(Default = 40f)]
    public float Seconds;
}

/// <summary>Activity state matching the <c>crowd.Agent</c> <c>act</c> enum schema.</summary>
public enum AgentAct : uint
{
    Stroll = 0,
    Run = 1,
    Enter = 2,
    Dance = 3,
}

/// <summary>Strongly-typed unmanaged row for <c>crowd.Agent</c> (zero per-frame heap allocation).</summary>
public struct AgentData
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

public static class Game
{
    private static readonly FieldSchema MaterialField = FieldSchema.AssetRef("icicle.material");

    private static readonly ComponentSchema AgentSchema = ComponentSchema.Create(
        ("index", FieldSchema.U32),
        ("seed", FieldSchema.U32),
        ("act", FieldSchema.EnumOf("stroll", "run", "enter", "dance")),
        ("at", FieldSchema.Vec2f),
        ("goal", FieldSchema.Vec2f),
        ("heading", FieldSchema.F32),
        ("speed", FieldSchema.F32),
        ("left", FieldSchema.F32),
        ("phase", FieldSchema.F32),
        ("dancing", FieldSchema.F32));

    private static readonly int AgIndexOff = AgentSchema.GetField("index").WordOffset;
    private static readonly int AgSeedOff = AgentSchema.GetField("seed").WordOffset;
    private static readonly int AgActOff = AgentSchema.GetField("act").WordOffset;
    private static readonly int AgAtOff = AgentSchema.GetField("at").WordOffset;
    private static readonly int AgGoalOff = AgentSchema.GetField("goal").WordOffset;
    private static readonly int AgHeadingOff = AgentSchema.GetField("heading").WordOffset;
    private static readonly int AgSpeedOff = AgentSchema.GetField("speed").WordOffset;
    private static readonly int AgLeftOff = AgentSchema.GetField("left").WordOffset;
    private static readonly int AgPhaseOff = AgentSchema.GetField("phase").WordOffset;
    private static readonly int AgDancingOff = AgentSchema.GetField("dancing").WordOffset;

    /// <summary>How many characters fill the plaza, what each is and the Animation Clips it moves by.</summary>
    public static ComponentDefinition<CrowdComponent> Crowd => CrowdComponent.Definition;

    /// <summary>What the characters wear: the model's own Materials, and what each may be swapped for.</summary>
    public static ComponentDefinition Wardrobe { get; } = ComponentDefinition.Define(
        "crowd.Wardrobe",
        ComponentSchema.Create(
            ("from", FieldSchema.Array(MaterialField, 4)),
            ("skins", FieldSchema.Array(MaterialField, 5)),
            ("tops", FieldSchema.Array(MaterialField, 8)),
            ("bottoms", FieldSchema.Array(MaterialField, 4)),
            ("hair", FieldSchema.Array(MaterialField, 5))));

    /// <summary>A character and what it is up to, its place and goal on the ground in meters.</summary>
    public static ComponentDefinition<AgentData> Agent { get; } = ComponentDefinition.Define(
        "crowd.Agent",
        AgentSchema,
        readRow: static (words, b) => new AgentData
        {
            Index = words[b + AgIndexOff],
            Seed = words[b + AgSeedOff],
            Act = (AgentAct)words[b + AgActOff],
            At = new Vector2(BitConverter.UInt32BitsToSingle(words[b + AgAtOff]), BitConverter.UInt32BitsToSingle(words[b + AgAtOff + 1])),
            Goal = new Vector2(BitConverter.UInt32BitsToSingle(words[b + AgGoalOff]), BitConverter.UInt32BitsToSingle(words[b + AgGoalOff + 1])),
            Heading = BitConverter.UInt32BitsToSingle(words[b + AgHeadingOff]),
            Speed = BitConverter.UInt32BitsToSingle(words[b + AgSpeedOff]),
            Left = BitConverter.UInt32BitsToSingle(words[b + AgLeftOff]),
            Phase = BitConverter.UInt32BitsToSingle(words[b + AgPhaseOff]),
            Dancing = BitConverter.UInt32BitsToSingle(words[b + AgDancingOff]),
        },
        writeRow: static (Span<uint> words, int b, in AgentData v) =>
        {
            words[b + AgIndexOff] = v.Index;
            words[b + AgSeedOff] = v.Seed;
            words[b + AgActOff] = (uint)v.Act;
            words[b + AgAtOff] = BitConverter.SingleToUInt32Bits(v.At.X);
            words[b + AgAtOff + 1] = BitConverter.SingleToUInt32Bits(v.At.Y);
            words[b + AgGoalOff] = BitConverter.SingleToUInt32Bits(v.Goal.X);
            words[b + AgGoalOff + 1] = BitConverter.SingleToUInt32Bits(v.Goal.Y);
            words[b + AgHeadingOff] = BitConverter.SingleToUInt32Bits(v.Heading);
            words[b + AgSpeedOff] = BitConverter.SingleToUInt32Bits(v.Speed);
            words[b + AgLeftOff] = BitConverter.SingleToUInt32Bits(v.Left);
            words[b + AgPhaseOff] = BitConverter.SingleToUInt32Bits(v.Phase);
            words[b + AgDancingOff] = BitConverter.SingleToUInt32Bits(v.Dancing);
        });

    /// <summary>Something round that characters walk around.</summary>
    public static ComponentDefinition<ObstacleComponent> Obstacle => ObstacleComponent.Definition;

    /// <summary>Swings the Camera about <c>target</c>, looking at it.</summary>
    public static ComponentDefinition<CrowdOrbitComponent> Orbit => CrowdOrbitComponent.Definition;

    private struct WorkAgent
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
    }

    private sealed class StageState
    {
        public required Func<double> Now { get; init; }
        public double Began;
        public double Frame;
        public double Step;
        public double ShownAt;
        public string Shown = string.Empty;
        public readonly List<WorkAgent> AgentsScratch = new(128);
        public readonly List<(double X, double Z)> BeforeScratch = new(128);
        public readonly List<(double X, double Z, double Radius)> BlocksScratch = new(32);
        public readonly HashSet<uint> ThereScratch = new(Most);
    }

    private static readonly ObjectResourceDefinition<StageState> Stage =
        ResourceDefinition.DefineObject<StageState>("crowd.Stage", state: false);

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

    private static double Clamp01(double x) => Math.Min(Math.Max(x, 0.0), 1.0);
    private static double Toward(double x, double to, double by) => x + Math.Min(Math.Max(to - x, -by), by);
    private static double Hypot(double dx, double dz) => Math.Sqrt(dx * dx + dz * dz);
    private static double NextRandom(ref uint seed) => Mulberry32.NextDouble(ref seed);
    private static (double X, double Z) Polar(double r, double angle) => (r * Math.Sin(angle), r * Math.Cos(angle));
    private static (double X, double Z) PlaceOf(uint index) => Polar(0.78 * Math.Sqrt(index + 0.6), index * Golden);

    private static void RecordFrameTime(StageState stage)
    {
        var now = stage.Now();
        stage.Frame += (now - stage.Began - stage.Frame) * 0.1;
        stage.Began = now;
    }

    private static uint[] ToUIntArray(object raw)
    {
        if (raw is uint[] ua) return ua;
        var oa = (object[])raw;
        var res = new uint[oa.Length];
        for (var i = 0; i < oa.Length; i++) res[i] = Convert.ToUInt32(oa[i], CultureInfo.InvariantCulture);
        return res;
    }

    private static void Choose(ref WorkAgent a)
    {
        var pick = a.Act == AgentAct.Dance ? 0.4 * NextRandom(ref a.Seed) : NextRandom(ref a.Seed);
        var angle = Math.Atan2(a.AtX, a.AtZ);
        var side = NextRandom(ref a.Seed) < 0.5 ? -1.0 : 1.0;
        a.Left = 25.0;
        if (pick > 0.66)
        {
            a.Act = AgentAct.Enter;
            (a.GoalX, a.GoalZ) = PlaceOf(a.Index);
        }
        else if (pick > 0.42)
        {
            a.Act = AgentAct.Run;
            (a.GoalX, a.GoalZ) = Polar(Outer - 2.5 * NextRandom(ref a.Seed), angle + side * (0.7 + 0.5 * NextRandom(ref a.Seed)));
        }
        else
        {
            a.Act = AgentAct.Stroll;
            var r = Inner + (Outer - Inner) * NextRandom(ref a.Seed);
            (a.GoalX, a.GoalZ) = Polar(r, angle + side * (0.35 + 0.65 * NextRandom(ref a.Seed)));
        }
    }

    private static AgentData Newcomer(uint index)
    {
        var (px, pz) = PlaceOf(index);
        var a = new WorkAgent
        {
            Index = index,
            Seed = unchecked((index + 1u) * 0x9e3779b1u),
            Act = AgentAct.Stroll,
            AtX = px,
            AtZ = pz,
        };
        a.Phase = NextRandom(ref a.Seed);
        if (index % 3u == 0u)
        {
            a.Act = AgentAct.Dance;
            a.Dancing = 1.0;
            a.Heading = 0.9 * (NextRandom(ref a.Seed) - 0.5);
            a.Left = 3.0 + 14.0 * NextRandom(ref a.Seed);
        }
        else
        {
            var r = Inner + (Outer - Inner) * ((index * 0.618034) % 1.0);
            (a.AtX, a.AtZ) = Polar(r, index * Golden);
            Choose(ref a);
            a.Speed = a.Act == AgentAct.Run ? RunSpeed : WalkSpeed;
            a.Heading = Math.Atan2(a.GoalX - a.AtX, a.GoalZ - a.AtZ);
        }
        return ToAgentData(in a);
    }

    private static AgentData ToAgentData(in WorkAgent a) => new()
    {
        Index = a.Index,
        Seed = a.Seed,
        Act = a.Act,
        At = new Vector2((float)a.AtX, (float)a.AtZ),
        Goal = new Vector2((float)a.GoalX, (float)a.GoalZ),
        Heading = (float)a.Heading,
        Speed = (float)a.Speed,
        Left = (float)a.Left,
        Phase = (float)a.Phase,
        Dancing = (float)a.Dancing,
    };

    private static void Avoid(in WorkAgent a, ref double pushX, ref double pushZ, double dx, double dz, double room)
    {
        var gap = Hypot(dx, dz);
        if (gap == 0.0) gap = 1e-3;
        if (gap > room) return;
        var k = ((room - gap) / room) * (1.5 + a.Speed);
        var nx = dx / gap;
        var nz = dz / gap;
        var ahead = -(nx * Math.Sin(a.Heading) + nz * Math.Cos(a.Heading));
        var aside = 0.9 * Math.Max(ahead, 0.0);
        pushX += k * (nx + aside * nz);
        pushZ += k * (nz - aside * nx);
    }

    private static readonly SystemDefinition KeysSystem = SystemDefinition.Define(
        "crowd.keys",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(HostInputPlugin.InputFrame),
            ["crowds"] = SystemParam.Query([QueryTerm.Write(Crowd)]),
            ["stage"] = SystemParam.ResMut(Stage),
        },
        run: static ctx =>
        {
            var stage = ctx.Resource<StageState>("stage");
            RecordFrameTime(stage);
            var change = 0;
            var input = ctx.Resource<InputFrameStore>("input");
            var events = input.Events;
            for (var i = 0; i < events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                if (events[i] is not KeyInputEvent { Phase: KeyPhase.Down } ke) continue;
                if (ke.Code is "ArrowUp" or "Equal" or "NumpadAdd") change += 10;
                if (ke.Code is "ArrowDown" or "Minus" or "NumpadSubtract") change -= 10;
            }
            if (change == 0) return;
            ctx.Query("crowds").ForEach((_, row) =>
            {
                var c = row.Get(Crowd);
                c.Count = (uint)Math.Clamp((int)c.Count + change, Fewest, Most);
                row.Set(Crowd, in c);
            });
        });

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "crowd.populate",
        on: CoreSchedules.First,
        after: ["crowd.keys"],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["crowds"] = SystemParam.Query([QueryTerm.Read(Crowd)]),
            ["agents"] = SystemParam.Query([QueryTerm.Read(Agent)]),
            ["stage"] = SystemParam.ResMut(Stage),
            ["commands"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var there = ctx.Resource<StageState>("stage").ThereScratch;
            var agents = ctx.Query("agents");
            var cmd = ctx.Commands;
            ctx.Query("crowds").ForEach((_, crow) =>
            {
                var c = crow.Get(Crowd);
                var count = c.Count;
                var character = c.Character.Value;
                there.Clear();
                agents.ForEachChunk((chunk, from, to) =>
                {
                    if (!chunk.TryGetColumn(Agent, out var aCol)) return;
                    var entities = chunk.Entities;
                    for (var i = from; i < to; i++)
                    {
                        var index = aCol.Get<AgentData>(i).Index;
                        if (index < count) there.Add(index);
                        else cmd.Despawn(entities[i]);
                    }
                });
                for (uint index = 0; index < count; index++)
                {
                    if (there.Contains(index)) continue;
                    var newcomer = Newcomer(index);
                    cmd.Spawn(
                        Agent.Init(in newcomer),
                        CoreComponents.Transform.Init(TransformData.Identity),
                        SceneComponents.SceneInstance.Init(("scene", character)),
                        AnimationComponents.AnimationPlayer.Init(AnimationPlayerData.Default));
                }
            });
        });

    private static readonly SystemDefinition WanderSystem = SystemDefinition.Define(
        "crowd.wander",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["agents"] = SystemParam.Query([QueryTerm.Write(Agent)]),
            ["obstacles"] = SystemParam.Query([QueryTerm.Read(Obstacle), QueryTerm.Read(CoreComponents.Transform)]),
            ["stage"] = SystemParam.ResMut(Stage),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var dt = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            var stage = ctx.Resource<StageState>("stage");
            var allList = stage.AgentsScratch;
            var beforeList = stage.BeforeScratch;
            var blocksList = stage.BlocksScratch;
            allList.Clear();
            beforeList.Clear();
            blocksList.Clear();

            var agents = ctx.Query("agents");
            agents.ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Agent, out var aCol)) return;
                for (var i = from; i < to; i++)
                {
                    var d = aCol.Get<AgentData>(i);
                    allList.Add(new WorkAgent
                    {
                        Index = d.Index,
                        Seed = d.Seed,
                        Act = d.Act,
                        AtX = d.At.X,
                        AtZ = d.At.Y,
                        GoalX = d.Goal.X,
                        GoalZ = d.Goal.Y,
                        Heading = d.Heading,
                        Speed = d.Speed,
                        Left = d.Left,
                        Phase = d.Phase,
                        Dancing = d.Dancing,
                    });
                    beforeList.Add((d.At.X, d.At.Y));
                }
            });

            ctx.Query("obstacles").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Obstacle, out var oCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var tCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var pos = tCol.Get<TransformData>(i).Translation;
                    blocksList.Add((pos.X, pos.Z, oCol.Get<ObstacleComponent>(i).Radius));
                }
            });

            var all = CollectionsMarshal.AsSpan(allList);
            var before = CollectionsMarshal.AsSpan(beforeList);
            var blocks = CollectionsMarshal.AsSpan(blocksList);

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
                    a.Left = 8.0 + 12.0 * NextRandom(ref a.Seed);
                    a.Heading = Math.Atan2(Math.Sin(a.Heading), Math.Cos(a.Heading));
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
                for (var j = 0; j < blocks.Length; j++)
                {
                    var (bx, bz, r) = blocks[j];
                    Avoid(in a, ref pushX, ref pushZ, x - bx, z - bz, r + 0.9);
                }

                var pace = (a.Act == AgentAct.Run ? RunSpeed : WalkSpeed) * (0.88 + 0.24 * ((a.Index * 0.39) % 1.0));
                var want = pace * Clamp01(0.35 + far);
                var vx = (dx / far) * want + pushX;
                var vz = (dz / far) * want + pushZ;
                var turn = Math.Atan2(vx, vz) - a.Heading;
                var shortTurn = Math.Atan2(Math.Sin(turn), Math.Cos(turn));
                a.Heading += Toward(0.0, shortTurn, 3.5 * dt);
                var speed = Math.Min(Hypot(vx, vz), pace) * Clamp01(1.2 - Math.Abs(shortTurn) / 1.6);
                a.Speed = Toward(a.Speed, speed, 3.0 * dt);
                a.AtX = x + Math.Sin(a.Heading) * a.Speed * dt;
                a.AtZ = z + Math.Cos(a.Heading) * a.Speed * dt;
                var run = Clamp01((a.Speed - WalkSpeed) / (RunSpeed - WalkSpeed));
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

            var cursor = 0;
            agents.ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Agent, out var aCol)) return;
                var span = CollectionsMarshal.AsSpan(allList);
                for (var i = from; i < to; i++)
                {
                    var updated = ToAgentData(in span[cursor++]);
                    aCol.Set(i, in updated);
                }
            });
        });

    private static readonly SystemDefinition AnimateSystem = SystemDefinition.Define(
        "crowd.animate",
        on: CoreSchedules.Update,
        after: ["crowd.wander"],
        paramsMap: new()
        {
            ["agents"] = SystemParam.ParallelQuery(
            [
                QueryTerm.Read(Agent),
                QueryTerm.Write(CoreComponents.Transform),
                QueryTerm.Write(AnimationComponents.AnimationPlayer),
            ]),
            ["crowds"] = SystemParam.Query([QueryTerm.Read(Crowd)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            var agents = ctx.Query("agents");
            ctx.Query("crowds").ForEach((_, crow) =>
            {
                var c = crow.Get(Crowd);
                var walk = c.Walk.Value;
                var run = c.Run.Value;
                var dance = c.Dance.Value;

                agents.ForEachChunk((chunk, from, to) =>
                {
                    if (!chunk.TryGetColumn(Agent, out var aCol) ||
                        !chunk.TryGetColumn(CoreComponents.Transform, out var tCol) ||
                        !chunk.TryGetColumn(AnimationComponents.AnimationPlayer, out var pCol))
                    {
                        return;
                    }
                    for (var i = from; i < to; i++)
                    {
                        var a = aCol.Get<AgentData>(i);
                        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, a.Heading);
                        var size = (float)(0.94 + 0.12 * ((a.Index * 0.7549) % 1.0));
                        tCol.Set(i, new TransformData(
                            new Vector3(a.At.X, 0f, a.At.Y),
                            new Vector4(q.X, q.Y, q.Z, q.W),
                            new Vector3(size)));

                        var running = Clamp01((a.Speed - WalkSpeed * 1.15) / (RunSpeed * 0.8 - WalkSpeed * 1.15));
                        var gait = 1.0 - a.Dancing;
                        var beat = elapsed + (a.Index % 4u);
                        var prev = pCol.Get<AnimationPlayerData>(i);
                        pCol.Set(i, prev with
                        {
                            Clip0 = walk,
                            Clip1 = run,
                            Clip2 = dance,
                            Clip3 = 0u,
                            Time = new Vector4(
                                (float)(a.Phase * WalkSeconds),
                                (float)(a.Phase * RunSeconds),
                                (float)(beat - Math.Floor(beat / DanceSeconds) * DanceSeconds),
                                0f),
                            Speed = Vector4.Zero,
                            Weight = new Vector4(
                                (float)(gait * (1.0 - running)),
                                (float)(gait * running),
                                a.Dancing,
                                0f),
                        });
                    }
                });
            });
        });

    private static readonly SystemDefinition DressSystem = SystemDefinition.Define(
        "crowd.dress",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["bare"] = SystemParam.Query(
                [QueryTerm.Read(AnimationComponents.SkinnedMesh)],
                new QueryFilter(Without: [MeshRendererComponents.MaterialOverrides])),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["agents"] = SystemParam.Query([QueryTerm.Read(Agent)]),
            ["wardrobes"] = SystemParam.Query([QueryTerm.Read(Wardrobe)]),
            ["commands"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var bare = ctx.Query("bare");
            if (!bare.Any()) return;
            var parents = ctx.Query("parents");
            var agents = ctx.Query("agents");
            var cmd = ctx.Commands;

            ctx.Query("wardrobes").ForEach((_, wrow) =>
            {
                var from = ToUIntArray(wrow.GetField(Wardrobe, "from"));
                var skins = ToUIntArray(wrow.GetField(Wardrobe, "skins"));
                var tops = ToUIntArray(wrow.GetField(Wardrobe, "tops"));
                var bottoms = ToUIntArray(wrow.GetField(Wardrobe, "bottoms"));
                var hair = ToUIntArray(wrow.GetField(Wardrobe, "hair"));

                bare.ForEach((e, _) =>
                {
                    Entity? wearer = e;
                    while (wearer.HasValue && !agents.Has(wearer.Value))
                    {
                        var prow = parents.Get(wearer.Value);
                        wearer = prow is null ? null : prow.GetField<Entity>(CoreComponents.ChildOf, "parent");
                    }
                    if (!wearer.HasValue) return;
                    var arow = agents.Get(wearer.Value);
                    if (arow is null) return;
                    var index = arow.Get(Agent).Index;
                    var seed = unchecked((index + 7u) * 0x85ebca6bu);
                    uint Pick(uint[] list)
                    {
                        var r = NextRandom(ref seed);
                        var slot = (int)Math.Floor(r * list.Length);
                        return (uint)slot < (uint)list.Length ? list[slot] : 0u;
                    }
                    var top = tops.Length > 0 ? tops[index % (uint)tops.Length] : 0u;
                    var fromFull = new uint[]
                    {
                        from.Length > 0 ? from[0] : 0u,
                        from.Length > 1 ? from[1] : 0u,
                        from.Length > 2 ? from[2] : 0u,
                        from.Length > 3 ? from[3] : 0u,
                        0u, 0u, 0u, 0u,
                    };
                    var toFull = new uint[]
                    {
                        Pick(skins),
                        top,
                        Pick(bottoms),
                        Pick(hair),
                        0u, 0u, 0u, 0u,
                    };
                    cmd.Insert(e, MeshRendererComponents.MaterialOverrides.Init(("from", fromFull), ("to", toFull)));
                });
            });
        });

    private static readonly SystemDefinition OrbitSystem = SystemDefinition.Define(
        "crowd.orbit",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["cameras"] = SystemParam.Query([QueryTerm.Read(Orbit), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("cameras").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Orbit, out var oCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var tCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var o = oCol.Get<CrowdOrbitComponent>(i);
                    var angle = o.Swing * Math.Sin((elapsed / o.Seconds) * 2.0 * Math.PI);
                    var (x, z) = Polar(o.Distance, angle);
                    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)angle) *
                            Quaternion.CreateFromAxisAngle(Vector3.UnitX, (float)(-Math.Atan2(o.Height, o.Distance)));
                    var tx = tCol.Get<TransformData>(i);
                    tCol.Set(i, tx with
                    {
                        Translation = new Vector3((float)(o.Target.X + x), o.Target.Y + o.Height, (float)(o.Target.Z + z)),
                        Rotation = new Vector4(q.X, q.Y, q.Z, q.W),
                    });
                }
            });
        });

    private static readonly SystemDefinition OverlaySystem = SystemDefinition.Define(
        "crowd.overlay",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["crowds"] = SystemParam.Query([QueryTerm.Read(Crowd)]),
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
                Key = $"crowd.{key}",
                Duration = Optional<double?>.Some(0.0),
            });
            ctx.Query("crowds").ForEach((_, row) =>
            {
                var count = row.Get(Crowd).Count;
                var joints = (count * (long)Joints).ToString("N0", CultureInfo.InvariantCulture);
                Show("count", $"{count} characters, {joints} joints");
            });
            Show("times", stage.Shown);
            Show("keys", "Up and Down add and remove 10");
        });

    /// <summary>A plaza full of people who stroll, run and dance, each blending from one to the other.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "crowd",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 640, ["height"] = 360 }),
            RenderPlugins.Default,
            HostInputPlugin.Instance,
        ],
        register:
        [
            Crowd, Wardrobe, Agent, Obstacle, Orbit, Stage,
            KeysSystem, PopulateSystem, WanderSystem, AnimateSystem, DressSystem, OrbitSystem, OverlaySystem,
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
                    [0.62f, 0.62f, 0.48f],
                    [3.3f, 2.65f, 1.95f],
                    [0.36f, 0.4f, 0.52f],
                    [0.2f, 0.16f, 0.13f]));
        });
}
