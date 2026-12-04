using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Types;

public static class Game
{
    private static readonly FieldSchema ClipField = FieldSchema.AssetRef("icicle.animationClip");
    private static readonly FieldSchema MaterialField = FieldSchema.AssetRef("icicle.material");

    /// <summary>How many characters fill the plaza, what each is and the Animation Clips it moves by.</summary>
    public static ComponentDefinition Crowd { get; } = ComponentDefinition.Define(
        "crowd.Crowd",
        ComponentSchema.Create(
            ("count", FieldSchema.U32.Default(80u)),
            ("character", FieldSchema.AssetRef(SceneComponents.SceneAssetKind.Id)),
            ("walk", ClipField),
            ("run", ClipField),
            ("dance", ClipField)));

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
    public static ComponentDefinition Agent { get; } = ComponentDefinition.Define(
        "crowd.Agent",
        ComponentSchema.Create(
            ("index", FieldSchema.U32),
            ("seed", FieldSchema.U32),
            ("act", FieldSchema.EnumOf("stroll", "run", "enter", "dance")),
            ("at", FieldSchema.Vec2f),
            ("goal", FieldSchema.Vec2f),
            ("heading", FieldSchema.F32),
            ("speed", FieldSchema.F32),
            ("left", FieldSchema.F32),
            ("phase", FieldSchema.F32),
            ("dancing", FieldSchema.F32)));

    /// <summary>Something round that characters walk around.</summary>
    public static ComponentDefinition Obstacle { get; } = ComponentDefinition.Define(
        "crowd.Obstacle",
        ComponentSchema.Create(("radius", FieldSchema.F32.Default(1f))));

    /// <summary>Swings the Camera about <c>target</c>, looking at it.</summary>
    public static ComponentDefinition Orbit { get; } = ComponentDefinition.Define(
        "crowd.Orbit",
        ComponentSchema.Create(
            ("target", FieldSchema.Vec3f),
            ("distance", FieldSchema.F32.Default(17f)),
            ("height", FieldSchema.F32.Default(8f)),
            ("swing", FieldSchema.F32.Default(0.35f)),
            ("seconds", FieldSchema.F32.Default(40f))));

    private sealed class StageState
    {
        public required IHostInput? Input { get; init; }
        public required Func<double> Now { get; init; }
        public double Began;
        public double Frame;
        public double Step;
        public double ShownAt;
        public string Shown = string.Empty;
    }

    private static readonly ResourceDefinition Stage =
        ResourceDefinition.DefineObject<StageState>("crowd.Stage", state: false);

    private sealed class AgentState
    {
        public uint Index;
        public uint Seed;
        public string Act = "stroll";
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

    private static (double X, double Z) PlaceOf(uint index) =>
        Polar(0.78 * Math.Sqrt(index + 0.6), index * Golden);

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

    private static void Choose(AgentState a)
    {
        var pick = a.Act == "dance" ? 0.4 * NextRandom(ref a.Seed) : NextRandom(ref a.Seed);
        var angle = Math.Atan2(a.AtX, a.AtZ);
        var side = NextRandom(ref a.Seed) < 0.5 ? -1.0 : 1.0;
        a.Left = 25.0;
        if (pick > 0.66)
        {
            a.Act = "enter";
            (a.GoalX, a.GoalZ) = PlaceOf(a.Index);
        }
        else if (pick > 0.42)
        {
            a.Act = "run";
            (a.GoalX, a.GoalZ) = Polar(Outer - 2.5 * NextRandom(ref a.Seed), angle + side * (0.7 + 0.5 * NextRandom(ref a.Seed)));
        }
        else
        {
            a.Act = "stroll";
            var r = Inner + (Outer - Inner) * NextRandom(ref a.Seed);
            (a.GoalX, a.GoalZ) = Polar(r, angle + side * (0.35 + 0.65 * NextRandom(ref a.Seed)));
        }
    }

    private static AgentState Newcomer(uint index)
    {
        var (px, pz) = PlaceOf(index);
        var a = new AgentState
        {
            Index = index,
            Seed = unchecked((index + 1u) * 0x9e3779b1u),
            AtX = px,
            AtZ = pz,
        };
        a.Phase = NextRandom(ref a.Seed);
        if (index % 3u == 0u)
        {
            a.Act = "dance";
            a.Dancing = 1.0;
            a.Heading = 0.9 * (NextRandom(ref a.Seed) - 0.5);
            a.Left = 3.0 + 14.0 * NextRandom(ref a.Seed);
        }
        else
        {
            var r = Inner + (Outer - Inner) * ((index * 0.618034) % 1.0);
            (a.AtX, a.AtZ) = Polar(r, index * Golden);
            Choose(a);
            a.Speed = a.Act == "run" ? RunSpeed : WalkSpeed;
            a.Heading = Math.Atan2(a.GoalX - a.AtX, a.GoalZ - a.AtZ);
        }
        return a;
    }

    private static ComponentInit AgentInit(AgentState a) => Agent.Init(
        ("index", a.Index),
        ("seed", a.Seed),
        ("act", a.Act),
        ("at", new float[] { (float)a.AtX, (float)a.AtZ }),
        ("goal", new float[] { (float)a.GoalX, (float)a.GoalZ }),
        ("heading", (float)a.Heading),
        ("speed", (float)a.Speed),
        ("left", (float)a.Left),
        ("phase", (float)a.Phase),
        ("dancing", (float)a.Dancing));

    private static void Avoid(AgentState a, ref double pushX, ref double pushZ, double dx, double dz, double room)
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
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["crowds"] = SystemParam.Query([QueryTerm.Write(Crowd)]),
            ["stage"] = SystemParam.ResMut(Stage),
        },
        run: static ctx =>
        {
            var stage = ctx.Resource<StageState>("stage");
            RecordFrameTime(stage);
            var change = 0;
            var events = stage.Input?.Drain();
            if (events is not null)
            {
                for (var i = 0; i < events.Count; i++)
                {
                    if (events[i] is not KeyInputEvent { Phase: KeyPhase.Down } ke) continue;
                    if (ke.Code is "ArrowUp" or "Equal" or "NumpadAdd") change += 10;
                    if (ke.Code is "ArrowDown" or "Minus" or "NumpadSubtract") change -= 10;
                }
            }
            if (change == 0) return;
            ctx.Query("crowds").ForEach((_, row) =>
            {
                var count = (int)row.GetField<uint>(Crowd, "count");
                row.SetField(Crowd, "count", (uint)Math.Clamp(count + change, Fewest, Most));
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
            ["commands"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var agents = ctx.Query("agents");
            var cmd = ctx.Commands;
            ctx.Query("crowds").ForEach((_, crow) =>
            {
                var count = crow.GetField<uint>(Crowd, "count");
                var character = crow.GetField<uint>(Crowd, "character");
                var there = new HashSet<uint>();
                agents.ForEach((e, arow) =>
                {
                    var index = arow.GetField<uint>(Agent, "index");
                    if (index < count) there.Add(index);
                    else cmd.Despawn(e);
                });
                for (uint index = 0; index < count; index++)
                {
                    if (there.Contains(index)) continue;
                    cmd.Spawn(
                        AgentInit(Newcomer(index)),
                        CoreComponents.Transform.Init(),
                        SceneComponents.SceneInstance.Init(("scene", character)),
                        AnimationComponents.AnimationPlayer.Init());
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
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var dt = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            var agents = ctx.Query("agents");
            var all = new List<AgentState>();
            agents.ForEach((_, row) =>
            {
                var at = row.GetField<float[]>(Agent, "at");
                var goal = row.GetField<float[]>(Agent, "goal");
                all.Add(new AgentState
                {
                    Index = row.GetField<uint>(Agent, "index"),
                    Seed = row.GetField<uint>(Agent, "seed"),
                    Act = row.GetField<string>(Agent, "act"),
                    AtX = at[0],
                    AtZ = at[1],
                    GoalX = goal[0],
                    GoalZ = goal[1],
                    Heading = row.GetField<float>(Agent, "heading"),
                    Speed = row.GetField<float>(Agent, "speed"),
                    Left = row.GetField<float>(Agent, "left"),
                    Phase = row.GetField<float>(Agent, "phase"),
                    Dancing = row.GetField<float>(Agent, "dancing"),
                });
            });

            var blocks = new List<(double X, double Z, double Radius)>();
            ctx.Query("obstacles").ForEach((_, row) =>
            {
                var radius = (double)row.GetField<float>(Obstacle, "radius");
                var pos = row.GetField<float[]>(CoreComponents.Transform, "translation");
                blocks.Add((pos[0], pos[2], radius));
            });

            var beforeX = new double[all.Count];
            var beforeZ = new double[all.Count];
            for (var i = 0; i < all.Count; i++)
            {
                beforeX[i] = all[i].AtX;
                beforeZ[i] = all[i].AtZ;
            }

            for (var i = 0; i < all.Count; i++)
            {
                var a = all[i];
                a.Left -= dt;
                var dx = a.GoalX - a.AtX;
                var dz = a.GoalZ - a.AtZ;
                var far = Hypot(dx, dz);
                if (far == 0.0) far = 1e-3;

                if (a.Act == "enter" && far < 0.4)
                {
                    a.Act = "dance";
                    a.Left = 8.0 + 12.0 * NextRandom(ref a.Seed);
                    a.Heading = Math.Atan2(Math.Sin(a.Heading), Math.Cos(a.Heading));
                }
                else if (a.Left <= 0.0 || (a.Act != "dance" && far < 0.6))
                {
                    Choose(a);
                }

                a.Dancing = Toward(a.Dancing, a.Act == "dance" ? 1.0 : 0.0, dt / 0.6);
                if (a.Act == "dance")
                {
                    a.Speed = Toward(a.Speed, 0.0, 4.0 * dt);
                    a.Heading = Toward(a.Heading, 0.9 * (((a.Index * 0.618034) % 1.0) - 0.5), 2.0 * dt);
                    continue;
                }

                double pushX = 0.0, pushZ = 0.0;
                var x = a.AtX;
                var z = a.AtZ;
                // shortcut: every pair is looked at; a grid is worth it past a thousand characters.
                for (var j = 0; j < all.Count; j++)
                {
                    if (j != i) Avoid(a, ref pushX, ref pushZ, x - beforeX[j], z - beforeZ[j], Room);
                }
                for (var j = 0; j < blocks.Count; j++)
                {
                    var (bx, bz, r) = blocks[j];
                    Avoid(a, ref pushX, ref pushZ, x - bx, z - bz, r + 0.9);
                }

                var pace = (a.Act == "run" ? RunSpeed : WalkSpeed) * (0.88 + 0.24 * ((a.Index * 0.39) % 1.0));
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
            for (var i = 0; i < all.Count; i++)
            {
                var a = all[i];
                for (var j = i + 1; j < all.Count; j++)
                {
                    var b = all[j];
                    var dx = b.AtX - a.AtX;
                    var dz = b.AtZ - a.AtZ;
                    var gap = Hypot(dx, dz);
                    if (gap == 0.0) gap = 1e-3;
                    if (gap >= Touch) continue;
                    var still = a.Act == "dance";
                    var other = b.Act == "dance";
                    var share = still == other ? 0.5 : still ? 0.0 : 1.0;
                    var k = (Touch - gap) / gap;
                    a.AtX -= dx * k * share;
                    a.AtZ -= dz * k * share;
                    b.AtX += dx * k * (1.0 - share);
                    b.AtZ += dz * k * (1.0 - share);
                }
            }

            var cursor = 0;
            agents.ForEach((_, row) =>
            {
                var a = all[cursor++];
                row.SetField(Agent, "index", a.Index);
                row.SetField(Agent, "seed", a.Seed);
                row.SetField(Agent, "act", a.Act);
                row.SetField(Agent, "at", new float[] { (float)a.AtX, (float)a.AtZ });
                row.SetField(Agent, "goal", new float[] { (float)a.GoalX, (float)a.GoalZ });
                row.SetField(Agent, "heading", (float)a.Heading);
                row.SetField(Agent, "speed", (float)a.Speed);
                row.SetField(Agent, "left", (float)a.Left);
                row.SetField(Agent, "phase", (float)a.Phase);
                row.SetField(Agent, "dancing", (float)a.Dancing);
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
                var walk = crow.GetField<uint>(Crowd, "walk");
                var run = crow.GetField<uint>(Crowd, "run");
                var dance = crow.GetField<uint>(Crowd, "dance");
                var clips = new uint[] { walk, run, dance, 0u };
                var zeroSpeed = new float[] { 0f, 0f, 0f, 0f };

                agents.ForEach((_, row) =>
                {
                    var index = row.GetField<uint>(Agent, "index");
                    var at = row.GetField<float[]>(Agent, "at");
                    var heading = (double)row.GetField<float>(Agent, "heading");
                    var speed = (double)row.GetField<float>(Agent, "speed");
                    var phase = (double)row.GetField<float>(Agent, "phase");
                    var dancing = (double)row.GetField<float>(Agent, "dancing");

                    row.SetField(CoreComponents.Transform, "translation", new float[] { at[0], 0f, at[1] });
                    row.SetField(CoreComponents.Transform, "rotation", new float[]
                    {
                        0f,
                        (float)Math.Sin(heading / 2.0),
                        0f,
                        (float)Math.Cos(heading / 2.0),
                    });
                    var size = (float)(0.94 + 0.12 * ((index * 0.7549) % 1.0));
                    row.SetField(CoreComponents.Transform, "scale", new float[] { size, size, size });

                    var running = Clamp01((speed - WalkSpeed * 1.15) / (RunSpeed * 0.8 - WalkSpeed * 1.15));
                    var gait = 1.0 - dancing;
                    var beat = elapsed + (index % 4u);
                    row.SetField(AnimationComponents.AnimationPlayer, "clip", clips);
                    row.SetField(AnimationComponents.AnimationPlayer, "time", new float[]
                    {
                        (float)(phase * WalkSeconds),
                        (float)(phase * RunSeconds),
                        (float)(beat - Math.Floor(beat / DanceSeconds) * DanceSeconds),
                        0f,
                    });
                    row.SetField(AnimationComponents.AnimationPlayer, "speed", zeroSpeed);
                    row.SetField(AnimationComponents.AnimationPlayer, "weight", new float[]
                    {
                        (float)(gait * (1.0 - running)),
                        (float)(gait * running),
                        (float)dancing,
                        0f,
                    });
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
                    var index = arow.GetField<uint>(Agent, "index");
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
            ctx.Query("cameras").ForEach((_, row) =>
            {
                var target = row.GetField<float[]>(Orbit, "target");
                var distance = (double)row.GetField<float>(Orbit, "distance");
                var height = (double)row.GetField<float>(Orbit, "height");
                var swing = (double)row.GetField<float>(Orbit, "swing");
                var seconds = (double)row.GetField<float>(Orbit, "seconds");

                var angle = swing * Math.Sin((elapsed / seconds) * 2.0 * Math.PI);
                var (x, z) = Polar(distance, angle);
                row.SetField(CoreComponents.Transform, "translation", new float[]
                {
                    (float)(target[0] + x),
                    (float)(target[1] + height),
                    (float)(target[2] + z),
                });
                var tilt = -Math.Atan2(height, distance) / 2.0;
                var sy = Math.Sin(angle / 2.0);
                var cy = Math.Cos(angle / 2.0);
                var sx = Math.Sin(tilt);
                var cx = Math.Cos(tilt);
                row.SetField(CoreComponents.Transform, "rotation", new float[]
                {
                    (float)(cy * sx),
                    (float)(sy * cx),
                    (float)(-sy * sx),
                    (float)(cy * cx),
                });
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
                var count = row.GetField<uint>(Crowd, "count");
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
                Input = ctx.Host.Input,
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
