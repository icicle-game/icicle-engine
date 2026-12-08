using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render.Extract;

/// <summary>A launched ball; the one with the lowest number is the oldest.</summary>
[IcicleComponent("pile.Ball")]
public partial struct BallComponent
{
    public uint Serial;
}

/// <summary>How many blocks the pile was built with, and how many balls were launched since.</summary>
public struct PileBuiltState
{
    public uint Count;
    public uint Launched;
}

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
    private const uint DynamicBodyKind = 1u;
    private const float MinImpactSpeed = 2.0f;
    private const double GlobalAudioCooldown = 0.05;
    private const double EntityAudioCooldown = 0.12;

    private static readonly uint[] Counts = [100u, 250u, 500u, 1000u, 1500u, 2000u];
    private static readonly int RigidBodyKindOff = PhysicsComponents.RigidBody.Schema.GetField("kind").WordOffset;
    private static readonly int VelocityLinearOff = PhysicsComponents.Velocity.Schema.GetField("linear").WordOffset;

    /// <summary>How many blocks stand on the table, and what they and the balls look like.</summary>
    public static ComponentDefinition Pile { get; } = ComponentDefinition.Define(
        "pile.Pile",
        ComponentSchema.Create(
            ("count", FieldSchema.U32.Default(1000u).Bounds(min: 0, max: 2000)),
            ("cube", FieldSchema.AssetRef("icicle.mesh")),
            ("plank", FieldSchema.AssetRef("icicle.mesh")),
            ("ball", FieldSchema.AssetRef("icicle.mesh")),
            ("ballMaterial", FieldSchema.AssetRef("icicle.material")),
            ("impactSound", FieldSchema.AssetRef(AudioAssets.AssetKindId)),
            ("materials", FieldSchema.Array(FieldSchema.AssetRef("icicle.material"), Colors))));

    /// <summary>Marks a block of the pile.</summary>
    public static ComponentDefinition Block { get; } = ComponentDefinition.DefineTag("pile.Block");

    /// <summary>A launched ball; the one with the lowest number is the oldest.</summary>
    public static ComponentDefinition<BallComponent> Ball => BallComponent.Definition;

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
    public static ResourceDefinition<PileBuiltState> Built { get; } = ResourceDefinition.Define<PileBuiltState>(
        "pile.Built",
        ComponentSchema.Create(
            ("count", FieldSchema.U32),
            ("launched", FieldSchema.U32)));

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
        ResourceDefinition.DefineObject<ConsoleState>("pile.Console", state: false);

    private sealed class CollisionAudioState
    {
        public double LastGlobalTime = -1.0;
        public readonly Dictionary<ulong, double> EntityCooldowns = [];
    }

    private static readonly ObjectResourceDefinition<CollisionAudioState> AudioStateRes =
        ResourceDefinition.DefineObject<CollisionAudioState>("pile.CollisionAudio", state: false);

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
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(HostInputPlugin.InputFrame),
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
                    console.FrameMs = Smooth(console.FrameMs, now.Value - console.Last.Value);
                console.Last = console.Began = now.Value;
            }
            var input = ctx.Resource<InputFrameStore>("input");
            var events = input.Events;
            var piles = ctx.Query("piles");
            var launchWriter = ctx.MessagesWriter("launch");
            var resetWriter = ctx.MessagesWriter("reset");

            for (var i = 0; i < events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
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
                    var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)b.Turn);
                    cmd.Spawn(
                        CoreComponents.Transform.Init(new TransformData(
                            new Vector3((float)b.X, (float)b.Y, (float)b.Z),
                            new Vector4(rot.X, rot.Y, rot.Z, rot.W),
                            Vector3.One)),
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
            var allAsked = new List<(Vector3 From, Vector3 Direction)>();
            foreach (var msg in ctx.MessagesReader("launches").Read())
            {
                var f = (float[])msg["from"]!;
                var d = (float[])msg["direction"]!;
                allAsked.Add((new Vector3(f[0], f[1], f[2]), new Vector3(d[0], d[1], d[2])));
            }
            if (allAsked.Count == 0) return;

            var startIdx = Math.Max(0, allAsked.Count - MaxBalls);
            var askedCount = allAsked.Count - startIdx;
            var flying = new List<(Entity Entity, uint Serial)>();
            ctx.Query("balls").ForEach((e, row) => flying.Add((e, row.Get(Ball).Serial)));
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
                    var length = Math.Sqrt((double)dir.X * dir.X + (double)dir.Y * dir.Y + (double)dir.Z * dir.Z);
                    if (length == 0.0) length = 1.0;
                    var linear = new float[]
                    {
                        (float)(dir.X / length * LaunchSpeed),
                        (float)(dir.Y / length * LaunchSpeed),
                        (float)(dir.Z / length * LaunchSpeed),
                    };
                    var serial = builtWords[1]++;
                    cmd.Spawn(
                        CoreComponents.Transform.Init(TransformData.Identity with { Translation = from }),
                        MeshRendererComponents.MeshRenderer.Init(("mesh", ball), ("material", ballMat)),
                        PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                        PhysicsComponents.Collider.Init(
                            ("shape", "sphere"),
                            ("radius", 0.5f),
                            ("density", 2400f),
                            ("friction", 0.5f),
                            ("flags", (uint)ColliderFlags.Events)),
                        PhysicsComponents.Velocity.Init(("linear", linear)),
                        Ball.Init(new BallComponent { Serial = serial }));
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
            ctx.Query("bodies").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.RigidBody, out var rbCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                var rbWords = rbCol.Words;
                var rbStride = rbCol.StrideWords;
                var entities = chunk.Entities;
                for (var i = from; i < to; i++)
                {
                    if (rbWords[i * rbStride + RigidBodyKindOff] == DynamicBodyKind &&
                        txCol.Get<TransformData>(i).Translation.Y < -25f)
                    {
                        cmd.Despawn(entities[i]);
                    }
                }
            });
        });

    private static readonly SystemDefinition CollisionAudioSystem = SystemDefinition.Define(
        "pile.collisionAudio",
        on: CoreSchedules.PostUpdate,
        before: [AudioPlugin.StepSystemId],
        edit: EditPolicy.Skip,
        pinned: true,
        paramsMap: new()
        {
            ["collisions"] = SystemParam.ReadMessages(PhysicsMessages.CollisionStarted),
            ["resets"] = SystemParam.ReadMessages(Reset),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["mixer"] = SystemParam.Res(AudioResources.AudioMixer),
            ["runtime"] = SystemParam.Res(AudioResources.AudioRuntime),
            ["assets"] = SystemParam.Res(CoreResources.Assets),
            ["state"] = SystemParam.Res(AudioStateRes),
            ["piles"] = SystemParam.Query([QueryTerm.Read(Pile)]),
            ["velocities"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.Velocity)]),
        },
        run: static ctx =>
        {
            var audioState = ctx.Resource<CollisionAudioState>("state");
            var reset = false;
            foreach (var _ in ctx.MessagesReader("resets").Read()) reset = true;
            if (reset)
            {
                audioState.LastGlobalTime = -1.0;
                audioState.EntityCooldowns.Clear();
            }

            var collisions = ctx.MessagesReader("collisions");
            var (cFrom, cTo) = collisions.Window;
            if (cFrom >= cTo)
            {
                collisions.MarkIteratedElsewhere();
                return;
            }

            uint clipHandle = 0u;
            ctx.Query("piles").ForEach((_, prow) =>
            {
                if (clipHandle == 0u) clipHandle = prow.GetField<uint>(Pile, "impactSound");
            });

            var elapsed = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            if (clipHandle == 0u || elapsed - audioState.LastGlobalTime < GlobalAudioCooldown)
            {
                foreach (var _ in collisions.Read()) { }
                return;
            }

            var velocities = ctx.Query("velocities");
            var loc = new RowLocation();
            Vector3 ReadLinear(Entity e)
            {
                if (!e.IsNone &&
                    velocities.Locate(e, ref loc) &&
                    loc.Chunk is not null &&
                    loc.Chunk.TryGetColumn(PhysicsComponents.Velocity, out var vCol))
                {
                    var vb = loc.Row * vCol.StrideWords + VelocityLinearOff;
                    var f = vCol.Floats;
                    return new Vector3(f[vb], f[vb + 1], f[vb + 2]);
                }
                return Vector3.Zero;
            }

            var bestSpeed = 0f;
            var bestA = Entity.None;
            var bestB = Entity.None;
            foreach (var msg in collisions.Read())
            {
                var a = (Entity)msg["a"]!;
                var b = (Entity)msg["b"]!;
                if (audioState.EntityCooldowns.TryGetValue(a.Raw, out var ta) && elapsed - ta < EntityAudioCooldown) continue;
                if (audioState.EntityCooldowns.TryGetValue(b.Raw, out var tb) && elapsed - tb < EntityAudioCooldown) continue;

                var speed = Vector3.Distance(ReadLinear(a), ReadLinear(b));
                if (speed >= MinImpactSpeed && speed > bestSpeed)
                {
                    bestSpeed = speed;
                    bestA = a;
                    bestB = b;
                }
            }

            if (bestSpeed < MinImpactSpeed) return;

            var assets = ctx.Resource<AssetStore>("assets");
            if (assets.GetData<AudioClip>(clipHandle) is null) return;

            var mixer = AudioMixerData.FromRecord(ctx.ReadResource("mixer"));
            var runtime = ctx.Resource<AudioRuntime>("runtime");
            var gain = Math.Clamp((bestSpeed - MinImpactSpeed) / 14f, 0.15f, 1.0f);
            var pitch = 0.88f + ((bestA.Raw % 7u) * 0.04f);
            var opts = new TransientPlayOptions(assets, mixer, clipHandle, AudioBuses.Sfx, gain, pitch, Loop: false, Offset: 0f);
            runtime.PlayTransient(in opts);

            audioState.LastGlobalTime = elapsed;
            audioState.EntityCooldowns[bestA.Raw] = elapsed;
            audioState.EntityCooldowns[bestB.Raw] = elapsed;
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
        requires: [RenderPlugins.Default, PhysicsPlugin.Instance, JoltPhysicsPlugin.Instance, AudioPlugin.Instance, HostInputPlugin.Instance],
        register:
        [
            Pile, Block, Ball, Launch, Reset, Built, ConsoleRes, AudioStateRes,
            InputSystem, BuildSystem, LaunchSystem, FallSystem, CollisionAudioSystem, HudSystem,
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
                Views = () => ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource),
                Now = () => ctx.Host.Now(),
            };
            ctx.World.InsertObjectResource(ConsoleRes, console);
            ctx.World.InsertObjectResource(AudioStateRes, new CollisionAudioState());
            ctx.OnStep(() =>
            {
                if (!console.Began.HasValue) return;
                console.StepMs = Smooth(console.StepMs, (ctx.Host.Now() ?? console.Began.Value) - console.Began.Value);
                console.Began = null;
            });
        });
}
