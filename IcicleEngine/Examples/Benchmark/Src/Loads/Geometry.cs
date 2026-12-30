using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.Extract;

/// <summary>Rotates its Entity around a tilted local Y axis.</summary>
[IcicleComponent("stress.geometry.Spin")]
public partial struct SpinComponent
{
    [IcicleField(Default = 0.45f)]
    public float Speed;

    public float Phase;
    public float Tilt;
}

/// <summary>Sweeps the camera across the dense hierarchical citadel to exercise HZB occlusion and Cluster DAG LOD.</summary>
[IcicleComponent("stress.geometry.OrbitCamera")]
public partial struct OrbitCameraComponent
{
    [IcicleField(Default = 0.24f)]
    public float OrbitSpeed;

    [IcicleField(Default = 0.31f)]
    public float ZoomSpeed;

    [IcicleField(Default = 3.2f)]
    public float TargetY;
}

/// <summary>Thousands of sculptures that turn in rings within rings, behind walls that hide some, under colored lights: Transforms down a hierarchy, culling and the Visibility Buffer.</summary>
public static class GeometryLoad
{
    private const int MaterialCount = 16;

    private static readonly int[] InstanceCounts = [256, 4_096, 32_768, 131_072];
    private static readonly int[] LightCounts = [16, 64, 128, LightingComponents.MaxDynamicLights];
    private static readonly ViewMode[] ViewModes = [ViewMode.Lit, ViewMode.Clusters, ViewMode.Lod, ViewMode.Triangles, ViewMode.Instances];

    private static readonly float[][] LightPalette =
    [
        [1.0f, 0.72f, 0.34f],
        [0.32f, 0.85f, 1.0f],
        [1.0f, 0.36f, 0.62f],
        [0.42f, 1.0f, 0.58f],
        [0.72f, 0.52f, 1.0f],
        [1.0f, 0.92f, 0.68f],
    ];

    public static ComponentDefinition<SpinComponent> Spin => SpinComponent.Definition;
    public static ComponentDefinition<OrbitCameraComponent> OrbitCamera => OrbitCameraComponent.Definition;
    public static ComponentDefinition Spawned { get; } = ComponentDefinition.DefineTag("stress.geometry.Spawned");

    public static ComponentDefinition Assets { get; } = ComponentDefinition.Define(
        "stress.geometry.Assets",
        ComponentSchema.Create(
            ("knot", FieldSchema.AssetRef("icicle.mesh")),
            ("sphere", FieldSchema.AssetRef("icicle.mesh")),
            ("box", FieldSchema.AssetRef("icicle.mesh")),
            ("materials", FieldSchema.Array(FieldSchema.AssetRef("icicle.material"), MaterialCount))));

    private sealed class State
    {
        public int BuiltTier = -1;
        public string RenderPath = "icicle.visibilityBuffer";
        public int ViewModeIndex;
        public float CitadelRadius = 22f;
    }

    private static readonly ObjectResourceDefinition<State> StateRes =
        ResourceDefinition.DefineObject<State>("stress.geometry.State", state: false);

    private static Vector4 LookAtQuat(double ex, double ey, double ez, double tx, double ty, double tz)
    {
        var zx = ex - tx;
        var zy = ey - ty;
        var zz = ez - tz;
        var zLen = Math.Sqrt(zx * zx + zy * zy + zz * zz);
        if (zLen == 0.0) zLen = 1.0;
        zx /= zLen;
        zy /= zLen;
        zz /= zLen;

        var xx = zz;
        var xz = -zx;
        var xLen = Math.Sqrt(xx * xx + xz * xz);
        if (xLen == 0.0) xLen = 1.0;
        xx /= xLen;
        xz /= xLen;

        var yx = zy * xz;
        var yy = zz * xx - zx * xz;
        var yz = -zy * xx;

        var trace = xx + yy + zz;
        if (trace > 0.0)
        {
            var s = Math.Sqrt(trace + 1.0) * 2.0;
            return new Vector4((float)((yz - zy) / s), (float)((zx - xz) / s), (float)(-yx / s), (float)(0.25 * s));
        }
        if (xx > yy && xx > zz)
        {
            var s = Math.Sqrt(1.0 + xx - yy - zz) * 2.0;
            return new Vector4((float)(0.25 * s), (float)(yx / s), (float)((zx + xz) / s), (float)((yz - zy) / s));
        }
        if (yy > zz)
        {
            var s = Math.Sqrt(1.0 + yy - xx - zz) * 2.0;
            return new Vector4((float)(yx / s), (float)(0.25 * s), (float)((yz + zy) / s), (float)((zx - xz) / s));
        }
        {
            var s = Math.Sqrt(1.0 + zz - xx - yy) * 2.0;
            return new Vector4((float)((zx + xz) / s), (float)((yz + zy) / s), (float)(0.25 * s), (float)(-yx / s));
        }
    }

    /// <summary>Draws the Scene the other way: through the Visibility Buffer or with Forward+.</summary>
    public static MessageDefinition SwitchPath { get; } = MessageDefinition.Define("stress.geometry.SwitchPath", ComponentSchema.Empty);

    /// <summary>Shows the next View Mode: lit, clusters, LOD, triangles or instances.</summary>
    public static MessageDefinition NextView { get; } = MessageDefinition.Define("stress.geometry.NextView", ComponentSchema.Empty);

    private static readonly SystemDefinition SwitchSystem = SystemDefinition.Define(
        "stress.geometry.switch",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["state"] = SystemParam.Res(StateRes),
            ["paths"] = SystemParam.ReadMessages(SwitchPath),
            ["modes"] = SystemParam.ReadMessages(NextView),
            ["cameras"] = SystemParam.Query([QueryTerm.Write(CameraComponents.Camera)], new QueryFilter(With: [OrbitCamera])),
            ["world"] = SystemParam.World(),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<State>("state");
            foreach (var _ in ctx.MessagesReader("paths").Read())
            {
                state.RenderPath = state.RenderPath == "icicle.visibilityBuffer" ? "icicle.forwardPlus" : "icicle.visibilityBuffer";
                ctx.Query("cameras").ForEach((_, row) => row.SetField(CameraComponents.Camera, "path", state.RenderPath));
            }
            foreach (var _ in ctx.MessagesReader("modes").Read())
            {
                state.ViewModeIndex = (state.ViewModeIndex + 1) % ViewModes.Length;
                ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource)?.SetMode("main", ViewModes[state.ViewModeIndex]);
            }
        });

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "stress.geometry.populate",
        on: CoreSchedules.Update,
        before: ["stress.geometry.spin", "stress.geometry.orbitCamera"],
        pinned: true,
        paramsMap: new()
        {
            ["state"] = SystemParam.Res(StateRes),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Game.Config), QueryTerm.Read(Assets)]),
            ["spawned"] = SystemParam.Query([QueryTerm.Read(Spawned)]),
            ["w"] = SystemParam.World(),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<State>("state");
            var targetTier = -1;
            uint knot = 0u, sphere = 0u, box = 0u;
            uint[] mats = [];

            ctx.Query("configs").ForEach((_, row) =>
            {
                if (targetTier >= 0) return;
                targetTier = (int)row.Get(Game.Config).Tier;
                knot = row.GetField<uint>(Assets, "knot");
                sphere = row.GetField<uint>(Assets, "sphere");
                box = row.GetField<uint>(Assets, "box");
                mats = row.GetField<uint[]>(Assets, "materials");
            });

            if (targetTier < 0 || targetTier == state.BuiltTier || mats.Length < MaterialCount) return;

            var w = ctx.World;
            var doomed = new List<Entity>();
            ctx.Query("spawned").ForEachChunk((chunk, from, to) =>
            {
                var ents = chunk.Entities;
                for (var i = from; i < to; i++) doomed.Add(ents[i]);
            });
            for (var i = 0; i < doomed.Count; i++)
            {
                if (w.Alive(doomed[i])) w.Despawn(doomed[i]);
            }

            var totalInstances = InstanceCounts[targetTier];
            var totalLights = LightCounts[targetTier];
            var occluders = Math.Clamp(totalInstances / 32, 8, 32);
            var sculptures = totalInstances - 1 - occluders;
            var footprint = MathF.Sqrt(sculptures) * 2.15f + 16f;
            state.CitadelRadius = footprint * 0.58f;

            var rng = 0x1c1c1e04u ^ ((uint)targetTier * 0x9e3779b1u);
            float NextRng()
            {
                unchecked
                {
                    rng = rng * 1664525u + 1013904223u;
                    return rng * (1.0f / 4294967296.0f);
                }
            }

            // 1. Base terrace deck (1 instance)
            w.Spawn(
                Spawned.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", box), ("material", mats[0])),
                CoreComponents.Transform.Init(TransformData.Identity with
                {
                    Translation = new Vector3(0f, -0.35f, 0f),
                    Scale = new Vector3(footprint * 2.2f, 0.7f, footprint * 2.2f),
                }));

            // 2. Concentric HZB occluder walls (occluders instances)
            for (var i = 0; i < occluders; i++)
            {
                var ring = i & 1;
                var angle = (i / (float)occluders) * MathF.Tau;
                var radius = state.CitadelRadius * (ring == 0 ? 0.36f : 0.68f);
                var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -angle);
                w.Spawn(
                    Spawned.Init(),
                    MeshRendererComponents.MeshRenderer.Init(("mesh", box), ("material", mats[1])),
                    CoreComponents.Transform.Init(new TransformData(
                        new Vector3(MathF.Cos(angle) * radius, 3.2f + ring * 1.4f, MathF.Sin(angle) * radius),
                        new Vector4(q.X, q.Y, q.Z, q.W),
                        new Vector3(1.1f, 6.4f + ring * 2.8f, 5.2f + ring * 1.6f))));
            }

            // 3. Hierarchical spinning ring/tower clusters (sculptures instances across all 16 materials)
            var clusterCount = Math.Clamp(sculptures / 16, 4, 256);
            var perCluster = sculptures / clusterCount;
            var remainder = sculptures % clusterCount;
            var spawned = 0;

            for (var c = 0; c < clusterCount; c++)
            {
                var countInCluster = perCluster + (c < remainder ? 1 : 0);
                var frac = (c + 0.5f) / clusterCount;
                var cAngle = c * 2.3999632f; // golden angle spiral
                var cRadius = MathF.Sqrt(frac) * state.CitadelRadius;
                var cY = 1.2f + (c % 4) * 1.8f;
                var pivotSpeed = (c % 2 == 0 ? 1f : -1f) * (0.14f + (c % 5) * 0.04f);

                var pivot = w.Spawn(
                    Spawned.Init(),
                    CoreComponents.Transform.Init(TransformData.Identity with
                    {
                        Translation = new Vector3(MathF.Cos(cAngle) * cRadius, cY, MathF.Sin(cAngle) * cRadius),
                    }),
                    Spin.Init(new SpinComponent
                    {
                        Speed = pivotSpeed,
                        Phase = cAngle,
                        Tilt = ((c % 3) - 1) * 0.06f,
                    }));

                var levels = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(countInCluster) * 0.5f));
                for (var k = 0; k < countInCluster; k++)
                {
                    var level = k % levels;
                    var ringIdx = k / levels;
                    var ringCap = Math.Max(1, (countInCluster + levels - 1) / levels);
                    var a = (ringIdx / (float)ringCap) * MathF.Tau + level * 0.55f;
                    var localR = 1.35f + (level % 3) * 0.85f + (ringIdx % 2) * 0.45f;
                    var localY = level * 1.55f;
                    var scale = 0.48f + NextRng() * 0.52f;
                    var mesh = (spawned % 3) switch
                    {
                        0 => knot,
                        1 => sphere,
                        _ => box,
                    };
                    var mat = mats[spawned % MaterialCount];
                    var childSpeed = (k % 2 == 0 ? 0.55f : -0.45f) * (0.6f + (k % 4) * 0.25f);
                    var phase = NextRng() * MathF.Tau;
                    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, phase);

                    w.Spawn(
                        CoreComponents.ChildOf.Init(("parent", pivot)),
                        MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", mat)),
                        CoreComponents.Transform.Init(new TransformData(
                            new Vector3(MathF.Cos(a) * localR, localY, MathF.Sin(a) * localR),
                            new Vector4(q.X, q.Y, q.Z, q.W),
                            new Vector3(scale))),
                        Spin.Init(new SpinComponent
                        {
                            Speed = childSpeed,
                            Phase = phase,
                            Tilt = ((k % 5) - 2) * 0.08f,
                        }));
                    spawned++;
                }
            }

            // 4. Dynamic PointLight (75%) + SpotLight (25%) ring pivot
            var lightPivot = w.Spawn(
                Spawned.Init(),
                CoreComponents.Transform.Init(TransformData.Identity),
                Spin.Init(new SpinComponent { Speed = -0.18f }));

            for (var i = 0; i < totalLights; i++)
            {
                var angle = (i / (float)totalLights) * MathF.Tau;
                var band = i % 3;
                var radius = state.CitadelRadius * (0.28f + band * 0.30f);
                var y = 5.5f + band * 4.0f;
                var pos = new Vector3(MathF.Cos(angle) * radius, y, MathF.Sin(angle) * radius);
                var color = LightPalette[i % LightPalette.Length];
                var range = 14f + state.CitadelRadius * 0.25f;

                if ((i & 3) == 0)
                {
                    var q = LookAtQuat(pos.X, pos.Y, pos.Z, pos.X * 0.5, 0.0, pos.Z * 0.5);
                    w.Spawn(
                        CoreComponents.ChildOf.Init(("parent", lightPivot)),
                        CoreComponents.Transform.Init(new TransformData(pos, q, Vector3.One)),
                        LightingComponents.SpotLight.Init(
                            ("color", color),
                            ("intensity", 48f),
                            ("range", range * 1.4f),
                            ("innerAngle", 0.32f),
                            ("outerAngle", 0.62f)));
                }
                else
                {
                    w.Spawn(
                        CoreComponents.ChildOf.Init(("parent", lightPivot)),
                        CoreComponents.Transform.Init(TransformData.Identity with { Translation = pos }),
                        LightingComponents.PointLight.Init(
                            ("color", color),
                            ("intensity", 24f),
                            ("range", range)));
                }
            }

            state.BuiltTier = targetTier;
        });

    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "stress.geometry.spin",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.ParallelQuery(
                [QueryTerm.Read(Spin), QueryTerm.Write(CoreComponents.Transform)],
                slicePartitions: 16),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Spin, out var spinCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var s = spinCol.Get<SpinComponent>(i);
                    var tx = txCol.Get<TransformData>(i);
                    var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, s.Phase + s.Speed * elapsed);
                    var q = s.Tilt != 0f
                        ? Quaternion.CreateFromAxisAngle(Vector3.UnitX, s.Tilt) * yaw
                        : yaw;
                    txCol.Set(i, tx with { Rotation = new Vector4(q.X, q.Y, q.Z, q.W) });
                }
            });
        });

    private static readonly SystemDefinition OrbitCameraSystem = SystemDefinition.Define(
        "stress.geometry.orbitCamera",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["state"] = SystemParam.Res(StateRes),
            ["q"] = SystemParam.Query([QueryTerm.Read(OrbitCamera), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<State>("state");
            var elapsed = (double)ctx.Resource<TimeData>("time").Elapsed;
            var minR = Math.Max(8.0, state.CitadelRadius * 0.42);
            var maxR = Math.Max(22.0, state.CitadelRadius * 1.48);

            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(OrbitCamera, out var camCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var cam = camCol.Get<OrbitCameraComponent>(i);
                    var tx = txCol.Get<TransformData>(i);
                    var angle = elapsed * cam.OrbitSpeed;
                    var zoom = 0.5 - 0.5 * Math.Cos(elapsed * cam.ZoomSpeed);
                    var radius = minR + (maxR - minR) * zoom;
                    var ex = Math.Sin(angle) * radius;
                    var ey = 5.5 + state.CitadelRadius * (0.22 + 0.34 * zoom);
                    var ez = Math.Cos(angle) * radius;
                    txCol.Set(i, tx with
                    {
                        Translation = new Vector3((float)ex, (float)ey, (float)ez),
                        Rotation = LookAtQuat(ex, ey, ez, 0.0, cam.TargetY, 0.0),
                    });
                }
            });
        });

    public static readonly Load Load = new()
    {
        Title = "Geometry",
        Scene = "icicle.scene:h0bqjp6wam",
        Light = new Lighting([0.58f, 1.0f, 0.48f], [2.4f, 2.25f, 2.05f], [0.24f, 0.30f, 0.42f], [0.10f, 0.09f, 0.08f]),
        Keys =
        [
            new("KeyV", "Forward+ or Visibility Buffer", SwitchPath),
            new("KeyM", "view mode", NextView),
        ],
        Asks = static (world, tier) =>
        {
            var state = world.GetObjectResource(StateRes)!;
            return $"{InstanceCounts[tier]:N0} instances | {LightCounts[tier]} lights | {MaterialCount} materials | {state.RenderPath} | {ViewModes[state.ViewModeIndex]}";
        },
        Reset = static world => world.InsertObjectResource(StateRes, new State()),
        Entries = [Spin, OrbitCamera, Spawned, Assets, SwitchPath, NextView, StateRes, SwitchSystem, PopulateSystem, SpinSystem, OrbitCameraSystem],
    };
}
