using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render.Extract;

/// <summary>Shared stress-template tier selector (0=smoke, 1=default, 2=heavy, 3=extreme).</summary>
[IcicleComponent("stress.Config")]
public partial struct StressConfigComponent
{
    [IcicleField(Default = 1u, Min = 0, Max = 3)]
    public uint Tier;
}

/// <summary>A fired high-velocity CCD cannonball; lowest serial is oldest.</summary>
[IcicleComponent("stress.Cannonball")]
public partial struct CannonballComponent
{
    public uint Serial;
}

/// <summary>Deterministic counters exposed for inspection and verification.</summary>
public struct PhysicsStressState
{
    public uint Tier;
    public uint Bodies;
    public uint Salvos;
    public uint QueriesExecuted;
    public uint RaycastHits;
    public uint OverlapHits;
}

public static class Game
{
    private const int ColorCount = 6;
    private const int MaxCannonballs = 32;
    private const int SalvoIntervalTicks = 180;
    private const int SalvoBallCount = 4;
    private const float SalvoSpeed = 48f;
    private const float CubeSize = 0.5f;
    private const float PlankX = 1.5f;
    private const float PlankY = 0.3f;
    private const float PlankZ = 0.5f;
    private const float CapsuleRadius = 0.22f;
    private const float CapsuleHalfHeight = 0.28f;
    private const float SphereRadius = 0.25f;
    private const float Gap = 0.008f;
    private const uint DynamicBodyKind = 1u;

    private readonly record struct TierSpec(string Name, uint Bodies, int QueriesPerStep, float CameraDist, float CameraHeight);

    private static readonly TierSpec[] Tiers =
    [
        new("smoke", 128u, 32, 18f, 11f),
        new("default", 2000u, 256, 36f, 21f),
        new("heavy", 6000u, 2048, 56f, 32f),
        new("extreme", 12000u, 8192, 78f, 44f),
    ];

    private static readonly int RigidBodyKindOff = PhysicsComponents.RigidBody.Schema.GetField("kind").WordOffset;

    public static ComponentDefinition<StressConfigComponent> Config => StressConfigComponent.Definition;

    public static ComponentDefinition Assets { get; } = ComponentDefinition.Define(
        "stress.Assets",
        ComponentSchema.Create(
            ("cube", FieldSchema.AssetRef("icicle.mesh")),
            ("plank", FieldSchema.AssetRef("icicle.mesh")),
            ("ball", FieldSchema.AssetRef("icicle.mesh")),
            ("ballMaterial", FieldSchema.AssetRef("icicle.material")),
            ("materials", FieldSchema.Array(FieldSchema.AssetRef("icicle.material"), ColorCount))));

    public static ComponentDefinition BodyTag { get; } = ComponentDefinition.DefineTag("stress.Body");

    public static ComponentDefinition<CannonballComponent> Cannonball => CannonballComponent.Definition;

    public static MessageDefinition FireSalvo { get; } = MessageDefinition.Define("stress.FireSalvo", ComponentSchema.Empty);

    public static MessageDefinition Rebuild { get; } = MessageDefinition.Define("stress.Rebuild", ComponentSchema.Empty);

    public static ResourceDefinition<PhysicsStressState> State { get; } = ResourceDefinition.Define<PhysicsStressState>(
        "stress.PhysicsState",
        ComponentSchema.Create(
            ("tier", FieldSchema.U32),
            ("bodies", FieldSchema.U32),
            ("salvos", FieldSchema.U32),
            ("queriesExecuted", FieldSchema.U32),
            ("raycastHits", FieldSchema.U32),
            ("overlapHits", FieldSchema.U32)));

    private sealed class RuntimeState
    {
        public required Func<double?> Now { get; init; }
        public uint BuiltTier = uint.MaxValue;
        public uint FixedTicks;
        public uint NextSerial;
        public uint PendingAutoSalvos;
        public double? LastMs;
        public double FrameMs;
        public RaycastRequest[] RayRequests = [];
        public QueryHit?[] RayResults = [];
        public OverlapShapeRequest[] OverlapRequests = [];
    }

    private static readonly ObjectResourceDefinition<RuntimeState> RuntimeRes =
        ResourceDefinition.DefineObject<RuntimeState>("stress.PhysicsRuntime", state: false);

    private enum ShapeKind : byte { Cube, Plank, Capsule, Sphere }

    private readonly record struct Placed(ShapeKind Kind, float X, float Y, float Z, float Yaw, int Color);

    private static uint ClampTier(uint tier) => Math.Min(tier, (uint)(Tiers.Length - 1));

    private static uint[] ToUIntArray(object raw)
    {
        if (raw is uint[] ua) return ua;
        var oa = (object[])raw;
        var res = new uint[oa.Length];
        for (var i = 0; i < oa.Length; i++) res[i] = Convert.ToUInt32(oa[i], CultureInfo.InvariantCulture);
        return res;
    }

    private static (float X, float Z) PlotOf(int index)
    {
        if (index == 0) return (0f, 0f);
        int first = 1, ring = 1;
        while (index >= first + ring * 6)
        {
            first += ring * 6;
            ring++;
        }
        var slot = ((index - first) * 5) % (ring * 6);
        var angle = (slot / (double)(ring * 6)) * Math.PI * 2.0 + ring * 0.42;
        var radius = ring * 4.4;
        return ((float)(Math.Cos(angle) * radius), (float)(Math.Sin(angle) * radius));
    }

    private static IEnumerable<Placed> Skyscraper(int stories, int colorOffset)
    {
        var y = 0f;
        var pillarH = 2f * (CapsuleRadius + CapsuleHalfHeight);
        var step = PlankZ + Gap;
        for (var s = 0; s < stories; s++)
        {
            var col = colorOffset + s;
            if (s % 4 == 1)
            {
                // 4 vertical capsule columns supporting a slab.
                var off = 0.56f;
                var cy = y + pillarH * 0.5f;
                yield return new Placed(ShapeKind.Capsule, -off, cy, -off, 0f, col);
                yield return new Placed(ShapeKind.Capsule, off, cy, -off, 0f, col);
                yield return new Placed(ShapeKind.Capsule, -off, cy, off, 0f, col);
                yield return new Placed(ShapeKind.Capsule, off, cy, off, 0f, col);
                y += pillarH + Gap;
            }
            else if (s % 4 == 3)
            {
                // 4 perimeter cubes plus an inner dynamic sphere.
                var cy = y + CubeSize * 0.5f;
                var off = 0.52f;
                yield return new Placed(ShapeKind.Cube, -off, cy, -off, 0f, col);
                yield return new Placed(ShapeKind.Cube, off, cy, -off, 0f, col);
                yield return new Placed(ShapeKind.Cube, -off, cy, off, 0f, col);
                yield return new Placed(ShapeKind.Cube, off, cy, off, 0f, col);
                yield return new Placed(ShapeKind.Sphere, 0f, y + SphereRadius, 0f, 0f, col + 2);
                y += CubeSize + Gap;
            }
            else
            {
                // Cross-stacked 3-plank deck.
                var across = (s & 2) != 0;
                var py = y + PlankY * 0.5f;
                var yaw = across ? MathF.PI * 0.5f : 0f;
                for (var i = -1; i <= 1; i++)
                {
                    var aside = i * step;
                    yield return new Placed(ShapeKind.Plank, across ? aside : 0f, py, across ? 0f : aside, yaw, col);
                }
                y += PlankY + Gap;
            }
        }
        yield return new Placed(ShapeKind.Sphere, 0f, y + SphereRadius, 0f, 0f, colorOffset + 3);
    }

    private static IEnumerable<Placed> LayoutTowers(int count)
    {
        var left = count;
        var stories = count <= 256 ? 12 : count <= 2500 ? 18 : 22;
        for (var p = 0; left > 0; p++)
        {
            var (px, pz) = PlotOf(p);
            var turn = p == 0 ? 0f : MathF.Atan2(px, pz);
            var cos = MathF.Cos(turn);
            var sin = MathF.Sin(turn);
            foreach (var b in Skyscraper(stories, p))
            {
                if (left-- <= 0) yield break;
                yield return new Placed(
                    b.Kind,
                    px + b.X * cos + b.Z * sin,
                    b.Y,
                    pz + b.Z * cos - b.X * sin,
                    b.Yaw + turn,
                    b.Color);
            }
        }
    }

    private static readonly SystemDefinition InputSystem = SystemDefinition.Define(
        "stress.physics.input",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(HostInputPlugin.InputFrame),
            ["runtime"] = SystemParam.ResMut(RuntimeRes),
            ["configs"] = SystemParam.Query([QueryTerm.Write(Config)]),
            ["salvo"] = SystemParam.WriteMessages(FireSalvo),
            ["rebuild"] = SystemParam.WriteMessages(Rebuild),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            var now = rt.Now();
            if (now.HasValue)
            {
                if (rt.LastMs.HasValue)
                {
                    var delta = now.Value - rt.LastMs.Value;
                    rt.FrameMs = rt.FrameMs == 0.0 ? delta : rt.FrameMs + (delta - rt.FrameMs) * 0.08;
                }
                rt.LastMs = now.Value;
            }

            var input = ctx.Resource<InputFrameStore>("input");
            var events = input.Events;
            var salvoWriter = ctx.MessagesWriter("salvo");
            var rebuildWriter = ctx.MessagesWriter("rebuild");
            var tierDelta = 0;
            for (var i = 0; i < events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                if (events[i] is not KeyInputEvent { Phase: KeyPhase.Down, Repeat: false } ke) continue;
                switch (ke.Code)
                {
                    case "ArrowUp": tierDelta++; break;
                    case "ArrowDown": tierDelta--; break;
                    case "Space": salvoWriter.Write(); break;
                    case "KeyR": rebuildWriter.Write(); break;
                }
            }
            if (tierDelta == 0) return;
            ctx.Query("configs").ForEach((_, row) =>
            {
                var cfg = row.Get(Config);
                cfg.Tier = (uint)Math.Clamp((int)cfg.Tier + tierDelta, 0, Tiers.Length - 1);
                row.Set(Config, in cfg);
            });
        });

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "stress.physics.build",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["runtime"] = SystemParam.ResMut(RuntimeRes),
            ["state"] = SystemParam.ResMut(State),
            ["rebuilds"] = SystemParam.ReadMessages(Rebuild),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Config), QueryTerm.Read(Assets)]),
            ["bodies"] = SystemParam.Query([], new QueryFilter(With: [BodyTag])),
            ["balls"] = SystemParam.Query([], new QueryFilter(With: [Cannonball])),
            ["cameras"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform)], new QueryFilter(With: [CameraComponents.Camera])),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var rebuild = false;
            foreach (var _ in ctx.MessagesReader("rebuilds").Read()) rebuild = true;

            var rt = ctx.Resource<RuntimeState>("runtime");
            var bodies = ctx.Query("bodies");
            var balls = ctx.Query("balls");
            var cameras = ctx.Query("cameras");
            var cmd = ctx.Commands;

            var cubeHalf = new[] { CubeSize * 0.5f, CubeSize * 0.5f, CubeSize * 0.5f };
            var plankHalf = new[] { PlankX * 0.5f, PlankY * 0.5f, PlankZ * 0.5f };
            var capsuleScale = new Vector3((CapsuleRadius * 2f) / CubeSize, (2f * (CapsuleRadius + CapsuleHalfHeight)) / CubeSize, (CapsuleRadius * 2f) / CubeSize);
            var sphereScale = new Vector3(SphereRadius / 0.5f);
            // Colliders are scaled with the mesh, so their sizes below are the mesh's own.

            ctx.Query("configs").ForEach((_, row) =>
            {
                var tier = ClampTier(row.Get(Config).Tier);
                if (rt.BuiltTier == tier && !rebuild) return;

                rt.BuiltTier = tier;
                rt.FixedTicks = 0u;
                rt.NextSerial = 0u;
                rt.PendingAutoSalvos = 0u;

                var spec = Tiers[tier];
                var words = ctx.ResourceWords("state");
                words[0] = tier;
                words[1] = spec.Bodies;
                words[2] = 0u;
                words[3] = 0u;
                words[4] = 0u;
                words[5] = 0u;

                bodies.ForEach((e, _) => cmd.Despawn(e));
                balls.ForEach((e, _) => cmd.Despawn(e));

                var pitch = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.Atan2(spec.CameraHeight * 0.72f, spec.CameraDist));
                cameras.ForEach((_, crow) =>
                {
                    crow.Set(CoreComponents.Transform, new TransformData(
                        new Vector3(0f, spec.CameraHeight, spec.CameraDist),
                        new Vector4(pitch.X, pitch.Y, pitch.Z, pitch.W),
                        Vector3.One));
                });

                var cube = row.GetField<uint>(Assets, "cube");
                var plank = row.GetField<uint>(Assets, "plank");
                var ball = row.GetField<uint>(Assets, "ball");
                var materials = ToUIntArray(row.GetField(Assets, "materials"));

                foreach (var b in LayoutTowers((int)spec.Bodies))
                {
                    var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, b.Yaw);
                    var mat = materials[b.Color % ColorCount];
                    var (mesh, scale, collider) = b.Kind switch
                    {
                        ShapeKind.Plank => (
                            plank,
                            Vector3.One,
                            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", plankHalf), ("friction", 0.58f), ("density", 520f))),
                        ShapeKind.Capsule => (
                            cube,
                            capsuleScale,
                            PhysicsComponents.Collider.Init(("shape", "capsule"), ("radius", CapsuleRadius / capsuleScale.X), ("halfHeight", CapsuleHalfHeight / capsuleScale.Y), ("friction", 0.55f), ("density", 600f))),
                        ShapeKind.Sphere => (
                            ball,
                            sphereScale,
                            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f), ("friction", 0.45f), ("restitution", 0.25f), ("density", 900f))),
                        _ => (
                            cube,
                            Vector3.One,
                            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", cubeHalf), ("friction", 0.58f), ("density", 520f))),
                    };

                    cmd.Spawn(
                        CoreComponents.Transform.Init(new TransformData(new Vector3(b.X, b.Y, b.Z), new Vector4(rot.X, rot.Y, rot.Z, rot.W), scale)),
                        MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", mat)),
                        PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                        collider,
                        BodyTag.Init());
                }
            });
        });

    private static readonly SystemDefinition SalvoSystem = SystemDefinition.Define(
        "stress.physics.salvo",
        on: CoreSchedules.Update,
        after: ["stress.physics.build"],
        paramsMap: new()
        {
            ["runtime"] = SystemParam.ResMut(RuntimeRes),
            ["state"] = SystemParam.ResMut(State),
            ["salvos"] = SystemParam.ReadMessages(FireSalvo),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Assets)]),
            ["balls"] = SystemParam.Query([QueryTerm.Read(Cannonball)]),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            if (rt.BuiltTier == uint.MaxValue) return;

            var asked = (int)rt.PendingAutoSalvos;
            rt.PendingAutoSalvos = 0u;
            foreach (var _ in ctx.MessagesReader("salvos").Read()) asked++;
            if (asked <= 0) return;

            var totalNew = asked * SalvoBallCount;
            var flying = new List<(Entity Entity, uint Serial)>();
            ctx.Query("balls").ForEach((e, row) => flying.Add((e, row.Get(Cannonball).Serial)));
            flying.Sort(static (a, b) => a.Serial.CompareTo(b.Serial));

            var cmd = ctx.Commands;
            var drop = Math.Min(flying.Count, Math.Max(0, flying.Count + totalNew - MaxCannonballs));
            for (var i = 0; i < drop; i++) cmd.Despawn(flying[i].Entity);

            var ccdFlags = (uint)(RigidBodyFlags.Ccd | RigidBodyFlags.CanSleep);
            var radius = Tiers[rt.BuiltTier].CameraDist * 0.7f;
            ctx.Query("configs").ForEach((_, row) =>
            {
                var ball = row.GetField<uint>(Assets, "ball");
                var ballMat = row.GetField<uint>(Assets, "ballMaterial");
                var words = ctx.ResourceWords("state");
                for (var s = 0; s < asked; s++)
                {
                    var salvoIdx = words[2]++;
                    var baseAngle = salvoIdx * 0.65f;
                    for (var k = 0; k < SalvoBallCount; k++)
                    {
                        var angle = baseAngle + k * (MathF.PI * 2f / SalvoBallCount);
                        var origin = new Vector3(MathF.Cos(angle) * radius, 4.5f + (k % 2) * 2.2f, MathF.Sin(angle) * radius);
                        var target = new Vector3(0f, 2.2f + (k % 3) * 1.4f, 0f);
                        var dir = Vector3.Normalize(target - origin) * SalvoSpeed;
                        var serial = rt.NextSerial++;
                        cmd.Spawn(
                            CoreComponents.Transform.Init(TransformData.Identity with { Translation = origin }),
                            MeshRendererComponents.MeshRenderer.Init(("mesh", ball), ("material", ballMat)),
                            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("flags", ccdFlags)),
                            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f), ("density", 3200f), ("friction", 0.45f), ("restitution", 0.2f)),
                            PhysicsComponents.Velocity.Init(("linear", new[] { dir.X, dir.Y, dir.Z })),
                            Cannonball.Init(new CannonballComponent { Serial = serial }));
                    }
                }
            });
        });

    private static readonly SystemDefinition QueryFanSystem = SystemDefinition.Define(
        "stress.physics.queries",
        on: CoreSchedules.FixedUpdate,
        after: [PhysicsPlugin.PhysicsSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["runtime"] = SystemParam.ResMut(RuntimeRes),
            ["state"] = SystemParam.ResMut(State),
            ["queries"] = SystemParam.Res(PhysicsResources.Queries),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            if (rt.BuiltTier == uint.MaxValue) return;
            if (!ctx.TryResource<IPhysicsQueries>("queries", out var queries)) return;

            var tick = ++rt.FixedTicks;
            if (tick % SalvoIntervalTicks == 0u) rt.PendingAutoSalvos++;

            var count = Tiers[rt.BuiltTier].QueriesPerStep;
            var rayCount = count / 2;
            var overlapCount = count - rayCount;
            var phase = tick * 0.13f;
            var ringRadius = Tiers[rt.BuiltTier].CameraDist * 0.55f;

            if (rt.RayRequests.Length < rayCount)
            {
                rt.RayRequests = new RaycastRequest[rayCount];
                rt.RayResults = new QueryHit?[rayCount];
            }
            var maxDist = ringRadius * 2f;
            for (var i = 0; i < rayCount; i++)
            {
                var a = phase + (i / (float)Math.Max(1, rayCount)) * MathF.PI * 2f;
                var y = 0.6f + (i % 8) * 0.9f;
                var origin = new Vector3(MathF.Cos(a) * ringRadius, y, MathF.Sin(a) * ringRadius);
                var target = new Vector3(MathF.Sin(a * 2f) * 1.5f, MathF.Max(0.1f, y * 0.45f), MathF.Cos(a * 2f) * 1.5f);
                var dir = Vector3.Normalize(target - origin);
                rt.RayRequests[i] = new RaycastRequest(origin, dir, maxDist);
            }
            var rayHits = (uint)queries.RaycastBatch(rt.RayRequests.AsSpan(0, rayCount), rt.RayResults.AsSpan(0, rayCount));

            if (rt.OverlapRequests.Length < overlapCount)
                rt.OverlapRequests = new OverlapShapeRequest[overlapCount];
            var sphereShape = QueryShape.Sphere(1.5f);
            var boxShape = QueryShape.Box(0.85f, 0.85f, 0.85f);
            for (var i = 0; i < overlapCount; i++)
            {
                var a = -phase + (i / (float)Math.Max(1, overlapCount)) * MathF.PI * 2f;
                var r = (i % 5) * 2.4f;
                var pose = QueryPose.At(new Vector3(MathF.Cos(a) * r, 0.7f + (i % 6) * 0.85f, MathF.Sin(a) * r));
                rt.OverlapRequests[i] = new OverlapShapeRequest((i & 1) == 0 ? sphereShape : boxShape, pose);
            }
            var overlapHits = (uint)queries.OverlapShapeBatch(rt.OverlapRequests.AsSpan(0, overlapCount), Span<Entity>.Empty);

            var words = ctx.ResourceWords("state");
            words[3] += (uint)count;
            words[4] += rayHits;
            words[5] += overlapHits;
        });

    private static readonly SystemDefinition FallSystem = SystemDefinition.Define(
        "stress.physics.fall",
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
                        txCol.Get<TransformData>(i).Translation.Y < -30f)
                    {
                        cmd.Despawn(entities[i]);
                    }
                }
            });
        });

    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "stress.physics.hud",
        on: CoreSchedules.PostUpdate,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["runtime"] = SystemParam.Res(RuntimeRes),
            ["state"] = SystemParam.Res(State),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            var words = ctx.ReadResourceWords("state");
            var tier = ClampTier(words[0]);
            var spec = Tiers[tier];
            var timing = rt.FrameMs > 0.0
                ? string.Create(CultureInfo.InvariantCulture, $" | {rt.FrameMs:F1} ms")
                : string.Empty;
            var label = string.Create(
                CultureInfo.InvariantCulture,
                $"Tier {tier} ({spec.Name}) | {spec.Bodies:N0} dynamic bodies | {spec.QueriesPerStep:N0} queries/step | hits {words[4] + words[5]:N0}{timing}");
            ctx.Screen.Print(label, new ScreenPrintOptions
            {
                Key = "stress.tier",
                Duration = Optional<double?>.Some(0.0),
            });
            ctx.Screen.Print("Up/Down: tier | Space: salvo | R: rebuild", new ScreenPrintOptions
            {
                Key = "stress.keys",
                Duration = Optional<double?>.Some(0.0),
                Color = new ScreenColor(1f, 0.88f, 0.65f),
            });
        });

    /// <summary>Extreme physics benchmark: mixed-shape skyscraper towers, ring sensors, CCD salvos, and ray/overlap query fans.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "stress.physics",
        requires:
        [
            RenderPlugins.Default,
            PhysicsPlugin.Instance,
            PluginRef.From(JoltPhysicsPlugin.Instance, new JsonObject
            {
                ["maxBodies"] = 20000,
                ["maxBodyPairs"] = 262144,
                ["maxContactConstraints"] = 65536,
                ["workerThreads"] = "auto",
            }),
            HostInputPlugin.Instance,
        ],
        register:
        [
            Config, Assets, BodyTag, Cannonball, FireSalvo, Rebuild, State, RuntimeRes,
            InputSystem, BuildSystem, SalvoSystem, QueryFanSystem, FallSystem, HudSystem,
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.52f, 1.0f, 0.48f],
                    [3.1f, 2.85f, 2.5f],
                    [0.48f, 0.55f, 0.68f],
                    [0.26f, 0.22f, 0.18f]));
            ctx.World.InsertObjectResource(RuntimeRes, new RuntimeState
            {
                Now = () => ctx.Host.Now(),
            });
        });
}
