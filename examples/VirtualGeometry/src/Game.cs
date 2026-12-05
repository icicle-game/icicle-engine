using System;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

public static class Game
{
    /// <summary>Turns its Entity about the world Y axis at <c>speed</c> radians per second.</summary>
    public static ComponentDefinition Spin { get; } = ComponentDefinition.Define(
        "vg.Spin",
        ComponentSchema.Create(("speed", FieldSchema.F32.Default(0.5f))));

    /// <summary>Orbits and sweeps a camera through the Virtual Geometry Citadel to exercise continuous LOD and HZB culling.</summary>
    public static ComponentDefinition OrbitCamera { get; } = ComponentDefinition.Define(
        "vg.OrbitCamera",
        ComponentSchema.Create(
            ("minRadius", FieldSchema.F32.Default(6.5f)),
            ("maxRadius", FieldSchema.F32.Default(28.0f)),
            ("height", FieldSchema.F32.Default(4.8f)),
            ("orbitSpeed", FieldSchema.F32.Default(0.24f)),
            ("zoomSpeed", FieldSchema.F32.Default(0.32f)),
            ("targetY", FieldSchema.F32.Default(2.4f))));

    private static float[] LookAtQuat(double ex, double ey, double ez, double tx, double ty, double tz)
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
        const double xy = 0.0;
        var xz = -zx;
        var xLen = Math.Sqrt(xx * xx + xz * xz);
        if (xLen == 0.0) xLen = 1.0;
        xx /= xLen;
        xz /= xLen;

        var yx = zy * xz - zz * xy;
        var yy = zz * xx - zx * xz;
        var yz = zx * xy - zy * xx;

        var trace = xx + yy + zz;
        if (trace > 0.0)
        {
            var s = Math.Sqrt(trace + 1.0) * 2.0;
            return [(float)((yz - zy) / s), (float)((zx - xz) / s), (float)((xy - yx) / s), (float)(0.25 * s)];
        }
        if (xx > yy && xx > zz)
        {
            var s = Math.Sqrt(1.0 + xx - yy - zz) * 2.0;
            return [(float)(0.25 * s), (float)((xy + yx) / s), (float)((zx + xz) / s), (float)((yz - zy) / s)];
        }
        if (yy > zz)
        {
            var s = Math.Sqrt(1.0 + yy - xx - zz) * 2.0;
            return [(float)((xy + yx) / s), (float)(0.25 * s), (float)((yz + zy) / s), (float)((zx - xz) / s)];
        }
        {
            var s = Math.Sqrt(1.0 + zz - xx - yy) * 2.0;
            return [(float)((zx + xz) / s), (float)((yz + zy) / s), (float)(0.25 * s), (float)((xy - yx) / s)];
        }
    }

    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "vg.spin",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query([QueryTerm.Read(Spin), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var dt = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            ctx.Query("q").ForEach((_, row) =>
            {
                var speed = (double)row.GetField<float>(Spin, "speed");
                var rot = row.GetField<float[]>(CoreComponents.Transform, "rotation");
                double x = rot[0], y = rot[1], z = rot[2], w = rot[3];
                var half = (speed * dt) / 2.0;
                var s = Math.Sin(half);
                var c = Math.Cos(half);
                row.SetField(CoreComponents.Transform, "rotation", new float[]
                {
                    (float)(c * x + s * z),
                    (float)(c * y + s * w),
                    (float)(c * z - s * x),
                    (float)(c * w - s * y),
                });
            });
        });

    private static readonly SystemDefinition OrbitCameraSystem = SystemDefinition.Define(
        "vg.orbitCamera",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query([QueryTerm.Read(OrbitCamera), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("q").ForEach((_, row) =>
            {
                var minRadius = (double)row.GetField<float>(OrbitCamera, "minRadius");
                var maxRadius = (double)row.GetField<float>(OrbitCamera, "maxRadius");
                var height = (double)row.GetField<float>(OrbitCamera, "height");
                var orbitSpeed = (double)row.GetField<float>(OrbitCamera, "orbitSpeed");
                var zoomSpeed = (double)row.GetField<float>(OrbitCamera, "zoomSpeed");
                var targetY = (double)row.GetField<float>(OrbitCamera, "targetY");

                var angle = Math.Sin(elapsed * orbitSpeed) * 0.85;
                var zoom = 0.5 - 0.5 * Math.Cos(elapsed * zoomSpeed);
                var radius = minRadius + (maxRadius - minRadius) * zoom;
                var ex = Math.Sin(angle) * radius;
                var ey = height + 5.2 * zoom;
                var ez = Math.Cos(angle) * radius + 4.0;
                row.SetField(CoreComponents.Transform, "translation", new float[] { (float)ex, (float)ey, (float)ez });
                row.SetField(CoreComponents.Transform, "rotation", LookAtQuat(ex, ey, ez, 0.0, targetY, -18.0));
            });
        });

    private static readonly SystemDefinition PopulateCitadelSystem = SystemDefinition.Define(
        "vg.populateCitadel",
        on: CoreSchedules.Startup,
        paramsMap: new() { ["w"] = SystemParam.World() },
        run: static ctx =>
        {
            // Procedurally populate 244 additional instances (on top of the 12 base scene entities = 256 total)
            // spanning a 96m x 96m terraced sculpture citadel for multi-million-triangle virtual geometry stress.
            var w = ctx.World;
            var assets = w.GetObjectResource<AssetStore>(CoreResources.Assets);
            if (assets is null) return;

            var knotMesh = assets.Load("icicle.mesh:pxv88pgwpn#mesh/TorusKnot");
            var sphereMesh = assets.Load("icicle.mesh:pxv88pgwpn#mesh/DisplacedSphere");
            var boxMesh = assets.Load("icicle.mesh:pxv88pgwpn#mesh/Box");
            var wallMat = assets.Load("icicle.material:km3djrvw40");
            var floorMat = assets.Load("icicle.material:fcms5em3km");

            var state = 0x1c1c1e04u;
            double NextRng()
            {
                unchecked
                {
                    state = state * 1664525u + 1013904223u;
                    return state / 4294967296.0;
                }
            }

            void SpawnInst(uint mesh, float[] translation, float[] scale, uint? material = null, float spinSpeed = 0f)
            {
                var yaw = NextRng() * Math.PI * 2.0;
                var rot = new float[] { 0f, (float)Math.Sin(yaw * 0.5), 0f, (float)Math.Cos(yaw * 0.5) };
                var meshInit = material.HasValue
                    ? MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material.Value))
                    : MeshRendererComponents.MeshRenderer.Init(("mesh", mesh));
                var txInit = CoreComponents.Transform.Init(
                    ("translation", translation),
                    ("scale", scale),
                    ("rotation", rot));
                if (spinSpeed != 0f)
                {
                    w.Spawn(meshInit, txInit, Spin.Init(("speed", spinSpeed)));
                }
                else
                {
                    w.Spawn(meshInit, txInit);
                }
            }

            // 1. Grand Plaza Terrace Extension & Elevated Tiers (4 structural decks)
            SpawnInst(boxMesh, [0f, -0.35f, -34f], [110f, 0.4f, 96f], floorMat);
            SpawnInst(boxMesh, [0f, 2.4f, -44f], [64f, 0.5f, 22f], floorMat);
            SpawnInst(boxMesh, [-32f, 3.6f, -24f], [14f, 0.5f, 42f], floorMat);
            SpawnInst(boxMesh, [32f, 3.6f, -24f], [14f, 0.5f, 42f], floorMat);

            // 2. Multi-Layer HZB Occluder Walls & Colonnade Arch Pillars (24 architectural occluders)
            for (var i = 0; i < 6; i++)
            {
                var z = -6f - i * 10f;
                SpawnInst(boxMesh, [-14f, 3.2f, z], [1.6f, 6.8f, 1.6f], wallMat);
                SpawnInst(boxMesh, [14f, 3.2f, z], [1.6f, 6.8f, 1.6f], wallMat);
            }
            for (var i = 0; i < 6; i++)
            {
                var z = -12f - i * 9f;
                SpawnInst(boxMesh, [-24f, 4.4f, z], [5.2f, 5.4f, 0.7f], wallMat);
                SpawnInst(boxMesh, [24f, 4.4f, z], [5.2f, 5.4f, 0.7f], wallMat);
            }

            // 3. Dense Multi-Tier Cluster DAG Sculpture Array (14 x 12 = 168 ground & mid-tier sculptures)
            for (var row = 0; row < 12; row++)
            {
                var z = -4.5 - row * 5.2;
                for (var col = 0; col < 14; col++)
                {
                    var x = (col - 6.5) * 5.8 + (row % 2 == 0 ? 0.6 : -0.6);
                    if (Math.Abs(x) < 2.4 && z > -16.0)
                    {
                        SpawnInst(
                            (row + col) % 2 == 0 ? knotMesh : sphereMesh,
                            [(float)(x * 4.2), (float)(5.2 + (row % 3) * 1.4), (float)(-36.0 - row * 2.2)],
                            [1.6f, 1.6f, 1.6f],
                            null,
                            (row + col) % 2 == 0 ? 0.35f : -0.3f);
                        continue;
                    }
                    var isKnot = (row * 3 + col) % 2 == 0;
                    var s = (float)(0.85 + NextRng() * 0.85);
                    var tierY = Math.Abs(x) > 25.0 ? 4.8f : z < -34.0 ? 3.8f : 1.05f * s;
                    var spin = (row + col) % 4 == 0 ? (isKnot ? 0.42f : -0.35f) : 0f;
                    SpawnInst(isKnot ? knotMesh : sphereMesh, [(float)x, tierY, (float)z], [s, s, s], null, spin);
                }
            }

            // 4. Monumental Elevated Sanctuary Towers & Crown Sculptures (48 towering distant LOD specimens)
            for (var i = 0; i < 48; i++)
            {
                var ring = i < 24 ? 0 : 1;
                var idx = i % 24;
                var angle = (idx / 24.0) * Math.PI * 1.6 - Math.PI * 0.8;
                var dist = ring == 0 ? 34.0 + (idx % 3) * 4.5 : 48.0 + (idx % 4) * 5.0;
                var x = Math.Sin(angle) * dist;
                var z = -22.0 - Math.Cos(angle) * dist * 0.85;
                var s = (float)(ring == 0 ? 2.1 + (idx % 3) * 0.35 : 2.8 + (idx % 3) * 0.5);
                var y = (float)(ring == 0 ? 4.2 + (idx % 4) * 1.6 : 6.5 + (idx % 5) * 2.1);
                SpawnInst(
                    i % 2 == 0 ? knotMesh : sphereMesh,
                    [(float)x, y, (float)z],
                    [s, s, s],
                    null,
                    i % 3 == 0 ? 0.25f : 0f);
            }
        });

    /// <summary>
    /// Large-scale Virtual Geometry Citadel: 256 total instanced high-poly Cluster DAG sculptures,
    /// multi-tiered architectural colonnades, elevated sanctuaries, and deep occluder walls,
    /// exercising Two-Pass Reversed-Z HZB culling, continuous Cluster DAG LOD, and page streaming.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "vg",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 320, ["height"] = 180 }),
            RenderPlugins.Default,
        ],
        register: [Spin, OrbitCamera, PopulateCitadelSystem, SpinSystem, OrbitCameraSystem],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.65f, 1.0f, 0.55f],
                    [2.8f, 2.65f, 2.45f],
                    [0.3f, 0.36f, 0.48f],
                    [0.12f, 0.11f, 0.1f]));
        });
}
