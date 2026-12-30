using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>Swings the Camera around the sculptures, near and far, so that their detail changes with the distance.</summary>
[IcicleComponent("gallery.OrbitCamera")]
public partial struct OrbitCameraComponent
{
    [IcicleField(Default = 6.5f)] public float MinRadius;
    [IcicleField(Default = 28.0f)] public float MaxRadius;
    [IcicleField(Default = 4.8f)] public float Height;
    [IcicleField(Default = 0.24f)] public float OrbitSpeed;
    [IcicleField(Default = 0.32f)] public float ZoomSpeed;
    [IcicleField(Default = 2.4f)] public float TargetY;
}

/// <summary>Asks for the 244 sculptures and walls around the twelve Entities of the Scene.</summary>
[IcicleComponent("gallery.Citadel")]
public partial struct CitadelComponent
{
    public bool Built;
}

/// <summary>Sculptures of far more triangles than the screen has pixels, drawn as clusters that what stands before them hides.</summary>
public static class VirtualGeometry
{
    public static IDefinedEntry[] Entries => [OrbitCameraComponent.Definition, CitadelComponent.Definition, OrbitSystem, BuildSystem];

    private static readonly SystemDefinition OrbitSystem = SystemDefinition.Define(
        "gallery.orbitCamera",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["cameras"] = SystemParam.Query([QueryTerm.Read(OrbitCameraComponent.Definition), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("cameras").ForEach((_, row) =>
            {
                var orbit = row.Get(OrbitCameraComponent.Definition);
                var angle = MathF.Sin(elapsed * orbit.OrbitSpeed) * 0.85f;
                var zoom = 0.5f - 0.5f * MathF.Cos(elapsed * orbit.ZoomSpeed);
                var radius = float.Lerp(orbit.MinRadius, orbit.MaxRadius, zoom);
                var eye = new Vector3(MathF.Sin(angle) * radius, orbit.Height + 5.2f * zoom, MathF.Cos(angle) * radius + 4f);
                row.Set(CoreComponents.Transform, row.Get(CoreComponents.Transform) with { Translation = eye, Rotation = Game.Look(eye, new Vector3(0, orbit.TargetY, -18)) });
            });
        });

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "gallery.buildCitadel",
        on: CoreSchedules.Update,
        paramsMap: new() { ["world"] = SystemParam.World(), ["citadels"] = SystemParam.Query([QueryTerm.Write(CitadelComponent.Definition)]) },
        run: static ctx =>
        {
            var build = false;
            ctx.Query("citadels").ForEach((_, row) =>
            {
                build |= !row.Get(CitadelComponent.Definition).Built;
                row.Set(CitadelComponent.Definition, new CitadelComponent { Built = true });
            });
            if (build) Build(ctx.World, ctx.World.GetObjectResource<AssetStore>(CoreResources.Assets)!);
        });

    private static void Build(World w, AssetStore assets)
    {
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

        void SpawnInst(uint mesh, Vector3 translation, Vector3 scale, uint? material = null, float spinSpeed = 0f)
        {
            var yaw = (float)(NextRng() * Math.PI * 2.0);
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            var meshInit = material.HasValue
                ? MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material.Value))
                : MeshRendererComponents.MeshRenderer.Init(("mesh", mesh));
            var txInit = CoreComponents.Transform.Init(new TransformData(translation, new Vector4(q.X, q.Y, q.Z, q.W), scale));
            if (spinSpeed != 0f)
                w.Spawn(SceneComponents.Generated.Init(), meshInit, txInit, SpinComponent.Definition.Init(new SpinComponent { Speed = spinSpeed }));
            else
                w.Spawn(SceneComponents.Generated.Init(), meshInit, txInit);
        }

        // 1. Grand Plaza Terrace Extension & Elevated Tiers (4 structural decks)
        SpawnInst(boxMesh, new Vector3(0f, -0.35f, -34f), new Vector3(110f, 0.4f, 96f), floorMat);
        SpawnInst(boxMesh, new Vector3(0f, 2.4f, -44f), new Vector3(64f, 0.5f, 22f), floorMat);
        SpawnInst(boxMesh, new Vector3(-32f, 3.6f, -24f), new Vector3(14f, 0.5f, 42f), floorMat);
        SpawnInst(boxMesh, new Vector3(32f, 3.6f, -24f), new Vector3(14f, 0.5f, 42f), floorMat);

        // 2. Multi-Layer HZB Occluder Walls & Colonnade Arch Pillars (24 architectural occluders)
        for (var i = 0; i < 6; i++)
        {
            var z = -6f - i * 10f;
            SpawnInst(boxMesh, new Vector3(-14f, 3.2f, z), new Vector3(1.6f, 6.8f, 1.6f), wallMat);
            SpawnInst(boxMesh, new Vector3(14f, 3.2f, z), new Vector3(1.6f, 6.8f, 1.6f), wallMat);
        }
        for (var i = 0; i < 6; i++)
        {
            var z = -12f - i * 9f;
            SpawnInst(boxMesh, new Vector3(-24f, 4.4f, z), new Vector3(5.2f, 5.4f, 0.7f), wallMat);
            SpawnInst(boxMesh, new Vector3(24f, 4.4f, z), new Vector3(5.2f, 5.4f, 0.7f), wallMat);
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
                        new Vector3((float)(x * 4.2), (float)(5.2 + (row % 3) * 1.4), (float)(-36.0 - row * 2.2)),
                        new Vector3(1.6f),
                        null,
                        (row + col) % 2 == 0 ? 0.35f : -0.3f);
                    continue;
                }
                var isKnot = (row * 3 + col) % 2 == 0;
                var s = (float)(0.85 + NextRng() * 0.85);
                var tierY = Math.Abs(x) > 25.0 ? 4.8f : z < -34.0 ? 3.8f : 1.05f * s;
                var spin = (row + col) % 4 == 0 ? (isKnot ? 0.42f : -0.35f) : 0f;
                SpawnInst(isKnot ? knotMesh : sphereMesh, new Vector3((float)x, tierY, (float)z), new Vector3(s), null, spin);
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
                new Vector3((float)x, y, (float)z),
                new Vector3(s),
                null,
                i % 3 == 0 ? 0.25f : 0f);
        }
    }
}
