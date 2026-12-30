using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Render;

/// <summary>A fired high-velocity CCD cannonball; lowest serial is oldest.</summary>
[IcicleComponent("stress.physics.Cannonball")]
public partial struct Cannonball
{
    public uint Serial;
}

[IcicleComponent("stress.physics.Assets")]
public partial struct PhysicsAssets
{
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Cube;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Plank;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Ball;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle BallMaterial;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray6<AssetHandle> Materials;
}

/// <summary>A piece of a tower.</summary>
[IcicleComponent("stress.physics.Body")]
public partial struct TowerPiece;

[IcicleMessage("stress.physics.FireSalvo")]
public partial struct FireSalvo;

/// <summary>Stacks the towers again.</summary>
[IcicleMessage("stress.physics.Rebuild")]
public partial struct Rebuild;

/// <summary>Deterministic counters exposed for inspection and verification.</summary>
[IcicleResource("stress.physics.State")]
public partial struct PhysicsCounters
{
    public uint Tier;
    public uint Bodies;
    public uint Salvos;
    public uint QueriesExecuted;
    public uint RaycastHits;
    public uint OverlapHits;
}

/// <summary>Towers of boxes, planks, capsules and balls under fire, while thousands of rays and shapes ask what they touch.</summary>
public static class PhysicsLoad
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

    private readonly record struct TierSpec(string Name, uint Bodies, int QueriesPerStep, float CameraDist, float CameraHeight);

    private static readonly TierSpec[] Tiers =
    [
        new("smoke", 128u, 32, 18f, 11f),
        new("default", 2000u, 256, 36f, 21f),
        new("heavy", 6000u, 2048, 56f, 32f),
        new("extreme", 12000u, 8192, 78f, 44f),
    ];

    private sealed class Runtime : IResource<Runtime>
    {
        public static ResourceDefinition<Runtime> Definition { get; } = ResourceDefinition.DefineObject<Runtime>("stress.physics.Runtime", state: false);

        public uint BuiltTier = uint.MaxValue;
        public uint FixedTicks;
        public uint NextSerial;
        public uint PendingAutoSalvos;
        public RaycastRequest[] RayRequests = [];
        public QueryHit?[] RayResults = [];
        public OverlapShapeRequest[] OverlapRequests = [];
    }

    private enum ShapeKind : byte { Cube, Plank, Capsule, Sphere }

    private readonly record struct Placed(ShapeKind Kind, float X, float Y, float Z, float Yaw, int Color);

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

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "stress.physics.build",
        on: CoreSchedules.Update,
        run: static (ResMut<Runtime> runtime, ResMut<PhysicsCounters> counters, MessageReader<Rebuild> rebuilds, Query<StressConfig, PhysicsAssets> configs,
            Query<With<TowerPiece>> pieces, Query<With<Cannonball>> balls, Query<Mut<Transform>, With<Camera>> cameras, Commands commands) =>
        {
            var rebuild = rebuilds.Any();
            var rt = runtime.Value;

            // Colliders are scaled with the mesh, so their sizes below are the mesh's own.
            var capsuleScale = new Vector3((CapsuleRadius * 2f) / CubeSize, (2f * (CapsuleRadius + CapsuleHalfHeight)) / CubeSize, (CapsuleRadius * 2f) / CubeSize);
            var sphereScale = new Vector3(SphereRadius / 0.5f);

            foreach (var (config, assets) in configs)
            {
                var tier = config.Tier;
                if (rt.BuiltTier == tier && !rebuild) continue;

                rt.BuiltTier = tier;
                rt.FixedTicks = 0u;
                rt.NextSerial = 0u;
                rt.PendingAutoSalvos = 0u;

                var spec = Tiers[tier];
                counters.Value = new PhysicsCounters { Tier = tier, Bodies = spec.Bodies };

                foreach (var (entity, _) in pieces) commands.Despawn(entity);
                foreach (var (entity, _) in balls) commands.Despawn(entity);

                var pitch = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.Atan2(spec.CameraHeight * 0.72f, spec.CameraDist));
                foreach (var (camera, _) in cameras) camera.Value = new Transform(new Vector3(0f, spec.CameraHeight, spec.CameraDist), pitch);

                foreach (var b in LayoutTowers((int)spec.Bodies))
                {
                    var (mesh, scale, collider) = b.Kind switch
                    {
                        ShapeKind.Plank => (
                            assets.Plank,
                            Vector3.One,
                            new Collider { HalfExtents = new(PlankX * 0.5f, PlankY * 0.5f, PlankZ * 0.5f), Friction = 0.58f, Density = 520f }),
                        ShapeKind.Capsule => (
                            assets.Cube,
                            capsuleScale,
                            new Collider { Shape = ColliderShapeKind.Capsule, Radius = CapsuleRadius / capsuleScale.X, HalfHeight = CapsuleHalfHeight / capsuleScale.Y, Friction = 0.55f, Density = 600f }),
                        ShapeKind.Sphere => (
                            assets.Ball,
                            sphereScale,
                            new Collider { Shape = ColliderShapeKind.Sphere, Radius = 0.5f, Friction = 0.45f, Restitution = 0.25f, Density = 900f }),
                        _ => (
                            assets.Cube,
                            Vector3.One,
                            new Collider { HalfExtents = new(CubeSize * 0.5f), Friction = 0.58f, Density = 520f }),
                    };

                    commands.Spawn(
                        new Transform(new Vector3(b.X, b.Y, b.Z), Quaternion.CreateFromAxisAngle(Vector3.UnitY, b.Yaw), scale),
                        new MeshRenderer { Mesh = mesh, Material = assets.Materials[b.Color % ColorCount] },
                        new RigidBody { Kind = RigidBodyKind.Dynamic },
                        collider,
                        new TowerPiece());
                }
            }
        });

    private static readonly SystemDefinition SalvoSystem = SystemDefinition.Define(
        "stress.physics.salvo",
        on: CoreSchedules.Update,
        after: ["stress.physics.build"],
        run: static (ResMut<Runtime> runtime, ResMut<PhysicsCounters> counters, MessageReader<FireSalvo> salvos,
            Query<PhysicsAssets> configs, Query<Cannonball> balls, Commands commands) =>
        {
            var rt = runtime.Value;
            if (rt.BuiltTier == uint.MaxValue) return;

            var asked = (int)rt.PendingAutoSalvos;
            rt.PendingAutoSalvos = 0u;
            foreach (var _ in salvos) asked++;
            if (asked <= 0) return;

            var totalNew = asked * SalvoBallCount;
            var flying = new List<(Entity Entity, uint Serial)>();
            foreach (var (entity, ball) in balls) flying.Add((entity, ball.Serial));
            flying.Sort(static (a, b) => a.Serial.CompareTo(b.Serial));

            var drop = Math.Min(flying.Count, Math.Max(0, flying.Count + totalNew - MaxCannonballs));
            for (var i = 0; i < drop; i++) commands.Despawn(flying[i].Entity);

            var radius = Tiers[rt.BuiltTier].CameraDist * 0.7f;
            foreach (PhysicsAssets assets in configs)
            {
                var firstSalvo = counters.Value.Salvos;
                counters.Value = counters.Value with { Salvos = firstSalvo + (uint)asked };
                for (var s = 0; s < asked; s++)
                {
                    var baseAngle = (firstSalvo + s) * 0.65f;
                    for (var k = 0; k < SalvoBallCount; k++)
                    {
                        var angle = baseAngle + k * (MathF.PI * 2f / SalvoBallCount);
                        var origin = new Vector3(MathF.Cos(angle) * radius, 4.5f + (k % 2) * 2.2f, MathF.Sin(angle) * radius);
                        var target = new Vector3(0f, 2.2f + (k % 3) * 1.4f, 0f);
                        commands.Spawn(
                            new Transform(origin),
                            new MeshRenderer { Mesh = assets.Ball, Material = assets.BallMaterial },
                            new RigidBody { Kind = RigidBodyKind.Dynamic, Flags = RigidBodyFlags.Ccd | RigidBodyFlags.CanSleep },
                            new Collider { Shape = ColliderShapeKind.Sphere, Radius = 0.5f, Density = 3200f, Friction = 0.45f, Restitution = 0.2f },
                            new Velocity { Linear = Vector3.Normalize(target - origin) * SalvoSpeed },
                            new Cannonball { Serial = rt.NextSerial++ });
                    }
                }
            }
        });

    private static readonly SystemDefinition QueryFanSystem = SystemDefinition.Define(
        "stress.physics.queries",
        on: CoreSchedules.FixedUpdate,
        after: [PhysicsPlugin.PhysicsSetId],
        edit: EditPolicy.Skip,
        run: static (ResMut<Runtime> runtime, ResMut<PhysicsCounters> counters, ResOpt<PhysicsQueries> physics) =>
        {
            var rt = runtime.Value;
            if (rt.BuiltTier == uint.MaxValue) return;
            if (physics.Value is not { } queries) return;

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

            var now = counters.Value;
            now.QueriesExecuted += (uint)count;
            now.RaycastHits += rayHits;
            now.OverlapHits += overlapHits;
            counters.Value = now;
        });

    private static readonly SystemDefinition FallSystem = SystemDefinition.Define(
        "stress.physics.fall",
        on: CoreSchedules.Update,
        run: static (Query<RigidBody, Transform> bodies, Commands commands) =>
        {
            foreach (var (entity, body, transform) in bodies)
            {
                if (body.Kind == RigidBodyKind.Dynamic && transform.Translation.Y < -30f) commands.Despawn(entity);
            }
        });

    public static readonly Load Load = new()
    {
        Title = "Physics",
        Scene = "icicle.scene:p57pwrsrav",
        Light = new Lighting([0.52f, 1.0f, 0.48f], [3.1f, 2.85f, 2.5f], [0.48f, 0.55f, 0.68f], [0.26f, 0.22f, 0.18f]),
        Keys =
        [
            new("Space", "fire", static world => world.Send(new FireSalvo())),
            new("KeyR", "rebuild", static world => world.Send(new Rebuild())),
        ],
        Asks = static (world, tier) =>
        {
            var counters = world.Resource<PhysicsCounters>();
            return $"{Tiers[tier].Bodies:N0} bodies | {Tiers[tier].QueriesPerStep:N0} queries a step | {counters.RaycastHits + counters.OverlapHits:N0} hits";
        },
        Reset = static world => world.SetResource(new Runtime()),
        Entries =
        [
            PhysicsAssets.Definition, TowerPiece.Definition, Cannonball.Definition, FireSalvo.Definition, Rebuild.Definition, PhysicsCounters.Definition, Runtime.Definition,
            BuildSystem, SalvoSystem, QueryFanSystem, FallSystem,
        ],
    };
}
