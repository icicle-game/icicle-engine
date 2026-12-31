using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Core;
using Icicle.Render;

/// <summary>Rotates its Entity around a tilted local Y axis.</summary>
[IcicleComponent("stress.geometry.Spin")]
public partial struct Spin
{
    public float Speed = 0.45f;
    public float Phase;
    public float Tilt;
}

/// <summary>Sweeps the camera across the dense hierarchical citadel to exercise HZB occlusion and Cluster DAG LOD.</summary>
[IcicleComponent("stress.geometry.OrbitCamera")]
public partial struct OrbitCamera
{
    public float OrbitSpeed = 0.24f;
    public float ZoomSpeed = 0.31f;
    public float TargetY = 3.2f;
}

[IcicleComponent("stress.geometry.Assets")]
public partial struct GeometryAssets
{
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Knot;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Sphere;
    [IcicleField(AssetKind = "icicle.mesh")] public AssetHandle Box;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray16<AssetHandle> Materials;
}

/// <summary>Marks what a tier has spawned, to clear it away for the next.</summary>
[IcicleComponent("stress.geometry.Spawned")]
public partial struct GeometrySpawned;

/// <summary>How far the sculptures reach, and what the keys of this load have chosen.</summary>
[IcicleResource("stress.geometry.State")]
public partial struct GeometryView
{
    public bool ForwardPlus;
    /// <summary>Which of the View Modes that the key goes through.</summary>
    public uint Mode;
    [IcicleField(Unit = "m")] public float Radius = 22f;

    public readonly string Path => ForwardPlus ? "icicle.forwardPlus" : "icicle.visibilityBuffer";
}

/// <summary>Draws the Scene the other way: through the Visibility Buffer or with Forward+.</summary>
[IcicleMessage("stress.geometry.SwitchPath")]
public partial struct SwitchPath;

/// <summary>Shows the next View Mode: lit, clusters, LOD, triangles or instances.</summary>
[IcicleMessage("stress.geometry.NextView")]
public partial struct NextView;

/// <summary>Thousands of sculptures that turn in rings within rings, behind walls that hide some, under colored lights: Transforms down a hierarchy, culling and the Visibility Buffer.</summary>
public static class GeometryLoad
{
    private const int MaterialCount = 16;

    private static readonly int[] InstanceCounts = [256, 4_096, 32_768, 131_072];
    private static readonly int[] LightCounts = [16, 64, 128, LightingComponents.MaxDynamicLights];
    private static readonly ViewMode[] ViewModes = [ViewMode.Lit, ViewMode.Clusters, ViewMode.Lod, ViewMode.Triangles, ViewMode.Instances];

    private static readonly Vector3[] LightPalette =
    [
        new(1.0f, 0.72f, 0.34f),
        new(0.32f, 0.85f, 1.0f),
        new(1.0f, 0.36f, 0.62f),
        new(0.42f, 1.0f, 0.58f),
        new(0.72f, 0.52f, 1.0f),
        new(1.0f, 0.92f, 0.68f),
    ];

    private static Quaternion LookAtQuat(double ex, double ey, double ez, double tx, double ty, double tz)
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
            return new Quaternion((float)((yz - zy) / s), (float)((zx - xz) / s), (float)(-yx / s), (float)(0.25 * s));
        }
        if (xx > yy && xx > zz)
        {
            var s = Math.Sqrt(1.0 + xx - yy - zz) * 2.0;
            return new Quaternion((float)(0.25 * s), (float)(yx / s), (float)((zx + xz) / s), (float)((yz - zy) / s));
        }
        if (yy > zz)
        {
            var s = Math.Sqrt(1.0 + yy - xx - zz) * 2.0;
            return new Quaternion((float)(yx / s), (float)(0.25 * s), (float)((yz + zy) / s), (float)((zx - xz) / s));
        }
        {
            var s = Math.Sqrt(1.0 + zz - xx - yy) * 2.0;
            return new Quaternion((float)((zx + xz) / s), (float)((yz + zy) / s), (float)(0.25 * s), (float)(-yx / s));
        }
    }

    private static readonly SystemDefinition SwitchSystem = SystemDefinition.Define(
        "stress.geometry.switch",
        on: CoreSchedules.Update,
        run: static (ResMut<GeometryView> view, RenderViews views, MessageReader<SwitchPath> paths, MessageReader<NextView> modes, Query<Mut<Camera>, With<OrbitCamera>> cameras) =>
        {
            foreach (var _ in paths)
            {
                view.Value = view.Value with { ForwardPlus = !view.Value.ForwardPlus };
                foreach (var (camera, _) in cameras) camera.Value = camera.Value with { Path = view.Value.Path };
            }
            foreach (var _ in modes)
            {
                view.Value = view.Value with { Mode = (view.Value.Mode + 1) % (uint)ViewModes.Length };
                views.SetMode("main", ViewModes[view.Value.Mode]);
            }
        });

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "stress.geometry.populate",
        on: CoreSchedules.Update,
        before: ["stress.geometry.spin", "stress.geometry.orbitCamera"],
        pinned: true,
        run: static (World world, Query<StressConfig, GeometryAssets> configs, Query<With<GeometrySpawned>> spawnedBefore) =>
        {
            if (!configs.TryFirst(out var config, out var assets) || config.Tier == world.Resource<Built>().Tier) return;
            var targetTier = (int)config.Tier;

            var doomed = new List<Entity>();
            foreach (var (entity, _) in spawnedBefore) doomed.Add(entity);
            foreach (var entity in doomed)
            {
                if (world.Alive(entity)) world.Despawn(entity);
            }

            var totalInstances = InstanceCounts[targetTier];
            var totalLights = LightCounts[targetTier];
            var occluders = Math.Clamp(totalInstances / 32, 8, 32);
            var sculptures = totalInstances - 1 - occluders;
            var footprint = MathF.Sqrt(sculptures) * 2.15f + 16f;
            var citadel = footprint * 0.58f;
            world.SetResource(world.Resource<GeometryView>() with { Radius = citadel });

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
            world.Spawn(
                new GeometrySpawned(),
                new MeshRenderer { Mesh = assets.Box, Material = assets.Materials[0] },
                new Transform(new Vector3(0f, -0.35f, 0f)) { Scale = new Vector3(footprint * 2.2f, 0.7f, footprint * 2.2f) });

            // 2. Concentric HZB occluder walls (occluders instances)
            for (var i = 0; i < occluders; i++)
            {
                var ring = i & 1;
                var angle = (i / (float)occluders) * MathF.Tau;
                var radius = citadel * (ring == 0 ? 0.36f : 0.68f);
                world.Spawn(
                    new GeometrySpawned(),
                    new MeshRenderer { Mesh = assets.Box, Material = assets.Materials[1] },
                    new Transform(
                        new Vector3(SimMath.Cos(angle) * radius, 3.2f + ring * 1.4f, SimMath.Sin(angle) * radius),
                        SimMath.AxisAngle(Vector3.UnitY, -angle),
                        new Vector3(1.1f, 6.4f + ring * 2.8f, 5.2f + ring * 1.6f)));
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
                var cRadius = MathF.Sqrt(frac) * citadel;
                var cY = 1.2f + (c % 4) * 1.8f;
                var pivotSpeed = (c % 2 == 0 ? 1f : -1f) * (0.14f + (c % 5) * 0.04f);

                var pivot = world.Spawn(
                    new GeometrySpawned(),
                    new Transform(new Vector3(SimMath.Cos(cAngle) * cRadius, cY, SimMath.Sin(cAngle) * cRadius)),
                    new Spin { Speed = pivotSpeed, Phase = cAngle, Tilt = ((c % 3) - 1) * 0.06f });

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
                        0 => assets.Knot,
                        1 => assets.Sphere,
                        _ => assets.Box,
                    };
                    var childSpeed = (k % 2 == 0 ? 0.55f : -0.45f) * (0.6f + (k % 4) * 0.25f);
                    var phase = NextRng() * MathF.Tau;

                    world.Spawn(
                        new ChildOf(pivot),
                        new MeshRenderer { Mesh = mesh, Material = assets.Materials[spawned % MaterialCount] },
                        new Transform(
                            new Vector3(SimMath.Cos(a) * localR, localY, SimMath.Sin(a) * localR),
                            SimMath.AxisAngle(Vector3.UnitY, phase),
                            new Vector3(scale)),
                        new Spin { Speed = childSpeed, Phase = phase, Tilt = ((k % 5) - 2) * 0.08f });
                    spawned++;
                }
            }

            // 4. Dynamic PointLight (75%) + SpotLight (25%) ring pivot
            var lightPivot = world.Spawn(new GeometrySpawned(), new Transform(), new Spin { Speed = -0.18f });

            for (var i = 0; i < totalLights; i++)
            {
                var angle = (i / (float)totalLights) * MathF.Tau;
                var band = i % 3;
                var radius = citadel * (0.28f + band * 0.30f);
                var y = 5.5f + band * 4.0f;
                var pos = new Vector3(SimMath.Cos(angle) * radius, y, SimMath.Sin(angle) * radius);
                var color = LightPalette[i % LightPalette.Length];
                var range = 14f + citadel * 0.25f;

                if ((i & 3) == 0)
                {
                    world.Spawn(
                        new ChildOf(lightPivot),
                        new Transform(pos, LookAtQuat(pos.X, pos.Y, pos.Z, pos.X * 0.5, 0.0, pos.Z * 0.5)),
                        new SpotLight { Color = color, Intensity = 48f, Range = range * 1.4f, InnerAngle = 0.32f, OuterAngle = 0.62f });
                }
                else
                {
                    world.Spawn(new ChildOf(lightPivot), new Transform(pos), new PointLight { Color = color, Intensity = 24f, Range = range });
                }
            }

            world.SetResource(world.Resource<Built>() with { Tier = targetTier });
        });

    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "stress.geometry.spin",
        on: CoreSchedules.Update,
        parallel: true,
        slicePartitions: 16,
        run: static (Query<Spin, Mut<Transform>> spinners, TimeData time) =>
        {
            var elapsed = time.Elapsed;
            foreach (var (spin, transform) in spinners)
            {
                var yaw = SimMath.AxisAngle(Vector3.UnitY, spin.Phase + spin.Speed * elapsed);
                var q = spin.Tilt != 0f
                    ? SimMath.AxisAngle(Vector3.UnitX, spin.Tilt) * yaw
                    : yaw;
                transform.Value = transform.Value with { Rotation = q };
            }
        });

    private static readonly SystemDefinition OrbitCameraSystem = SystemDefinition.Define(
        "stress.geometry.orbitCamera",
        on: CoreSchedules.Update,
        run: static (GeometryView view, TimeData time, Query<OrbitCamera, Mut<Transform>> cameras) =>
        {
            var elapsed = (double)time.Elapsed;
            var minR = Math.Max(8.0, view.Radius * 0.42);
            var maxR = Math.Max(22.0, view.Radius * 1.48);
            foreach (var (camera, transform) in cameras)
            {
                var angle = elapsed * camera.OrbitSpeed;
                var zoom = 0.5 - 0.5 * SimMath.Cos(elapsed * camera.ZoomSpeed);
                var radius = minR + (maxR - minR) * zoom;
                var ex = SimMath.Sin(angle) * radius;
                var ey = 5.5 + view.Radius * (0.22 + 0.34 * zoom);
                var ez = SimMath.Cos(angle) * radius;
                transform.Value = transform.Value with
                {
                    Translation = new Vector3((float)ex, (float)ey, (float)ez),
                    Rotation = LookAtQuat(ex, ey, ez, 0.0, camera.TargetY, 0.0),
                };
            }
        });

    public static readonly Load Load = new()
    {
        Title = "Geometry",
        Scene = "icicle.scene:h0bqjp6wam",
        Light = new Lighting([0.58f, 1.0f, 0.48f], [2.4f, 2.25f, 2.05f], [0.24f, 0.30f, 0.42f], [0.10f, 0.09f, 0.08f]),
        Keys =
        [
            new("KeyV", "Forward+ or Visibility Buffer", static world => world.Send(new SwitchPath())),
            new("KeyM", "view mode", static world => world.Send(new NextView())),
        ],
        Asks = static (world, tier) =>
        {
            var view = world.Resource<GeometryView>();
            return $"{InstanceCounts[tier]:N0} instances | {LightCounts[tier]} lights | {MaterialCount} materials | {view.Path} | {ViewModes[view.Mode]}";
        },
        Reset = static world => world.SetResource(new GeometryView()),
        Entries =
        [
            Spin.Definition, OrbitCamera.Definition, GeometrySpawned.Definition, GeometryAssets.Definition, SwitchPath.Definition, NextView.Definition, GeometryView.Definition,
            SwitchSystem, PopulateSystem, SpinSystem, OrbitCameraSystem,
        ],
    };
}
