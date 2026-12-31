using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Render;

/// <summary>Swings the Camera around the sculptures, near and far, so that their detail changes with the distance.</summary>
[IcicleComponent("gallery.OrbitCamera")]
public partial struct OrbitCamera
{
    public float MinRadius = 6.5f;
    public float MaxRadius = 28f;
    public float Height = 4.8f;
    public float OrbitSpeed = 0.24f;
    public float ZoomSpeed = 0.32f;
    public float TargetY = 2.4f;
}

/// <summary>Asks for the 244 sculptures and walls around the twelve Entities of the Scene.</summary>
[IcicleComponent("gallery.Citadel")]
public partial struct Citadel
{
    public bool Built;
}

/// <summary>Sculptures of far more triangles than the screen has pixels, drawn as clusters that what stands before them hides.</summary>
public static class VirtualGeometry
{
    public static IDefinedEntry[] Entries => [OrbitCamera.Definition, Citadel.Definition, OrbitSystem, BuildSystem];

    private static readonly SystemDefinition OrbitSystem = SystemDefinition.Define(
        "gallery.orbitCamera",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<OrbitCamera, Mut<Transform>> cameras) =>
        {
            foreach (var (orbit, at) in cameras)
            {
                var angle = SimMath.Sin(time.Elapsed * orbit.OrbitSpeed) * 0.85f;
                var zoom = 0.5f - 0.5f * SimMath.Cos(time.Elapsed * orbit.ZoomSpeed);
                var radius = SimMath.Lerp(orbit.MinRadius, orbit.MaxRadius, zoom);
                var eye = new Vector3(SimMath.Sin(angle) * radius, orbit.Height + 5.2f * zoom, SimMath.Cos(angle) * radius + 4f);
                at.Value = at.Value with { Translation = eye, Rotation = SimMath.LookAt(eye, new Vector3(0, orbit.TargetY, -18), Vector3.UnitY) };
            }
        });

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "gallery.buildCitadel",
        on: CoreSchedules.Update,
        run: static (Commands commands, AssetStore assets, Query<Mut<Citadel>> citadels) =>
        {
            var build = false;
            foreach (Mut<Citadel> citadel in citadels)
            {
                build |= !citadel.Value.Built;
                citadel.Value = new Citadel { Built = true };
            }
            if (build) Build(commands, assets);
        });

    private static void Build(Commands commands, AssetStore assets)
    {
        var knot = assets.Load("icicle.mesh:pxv88pgwpn#mesh/TorusKnot");
        var sphere = assets.Load("icicle.mesh:pxv88pgwpn#mesh/DisplacedSphere");
        var box = assets.Load("icicle.mesh:pxv88pgwpn#mesh/Box");
        var wall = assets.Load("icicle.material:km3djrvw40");
        var floor = assets.Load("icicle.material:fcms5em3km");

        var state = 0x1c1c1e04u;
        double Random()
        {
            state = unchecked(state * 1664525u + 1013904223u);
            return state / 4294967296.0;
        }

        void Place(uint mesh, Vector3 at, Vector3 scale, uint material = 0, float spin = 0f)
        {
            var turn = SimMath.AxisAngle(Vector3.UnitY, (float)(Random() * Math.PI * 2.0));
            var placed = commands.Spawn(new Generated(), new MeshRenderer { Mesh = mesh, Material = material }, new Transform(at, turn, scale));
            if (spin != 0f) commands.Set(placed, new Spin { Speed = spin });
        }

        // Four decks.
        Place(box, new Vector3(0f, -0.35f, -34f), new Vector3(110f, 0.4f, 96f), floor);
        Place(box, new Vector3(0f, 2.4f, -44f), new Vector3(64f, 0.5f, 22f), floor);
        Place(box, new Vector3(-32f, 3.6f, -24f), new Vector3(14f, 0.5f, 42f), floor);
        Place(box, new Vector3(32f, 3.6f, -24f), new Vector3(14f, 0.5f, 42f), floor);

        // Twelve pillars and twelve walls, which hide what stands behind them.
        for (var i = 0; i < 6; i++)
        {
            var z = -6f - i * 10f;
            Place(box, new Vector3(-14f, 3.2f, z), new Vector3(1.6f, 6.8f, 1.6f), wall);
            Place(box, new Vector3(14f, 3.2f, z), new Vector3(1.6f, 6.8f, 1.6f), wall);
        }
        for (var i = 0; i < 6; i++)
        {
            var z = -12f - i * 9f;
            Place(box, new Vector3(-24f, 4.4f, z), new Vector3(5.2f, 5.4f, 0.7f), wall);
            Place(box, new Vector3(24f, 4.4f, z), new Vector3(5.2f, 5.4f, 0.7f), wall);
        }

        // Twelve rows of fourteen sculptures. Those that would stand before the Camera go up and to the back.
        for (var row = 0; row < 12; row++)
        {
            var z = -4.5 - row * 5.2;
            for (var col = 0; col < 14; col++)
            {
                var x = (col - 6.5) * 5.8 + (row % 2 == 0 ? 0.6 : -0.6);
                if (Math.Abs(x) < 2.4 && z > -16.0)
                {
                    var even = (row + col) % 2 == 0;
                    Place(even ? knot : sphere, new Vector3((float)(x * 4.2), (float)(5.2 + (row % 3) * 1.4), (float)(-36.0 - row * 2.2)), new Vector3(1.6f), spin: even ? 0.35f : -0.3f);
                    continue;
                }
                var isKnot = (row * 3 + col) % 2 == 0;
                var size = (float)(0.85 + Random() * 0.85);
                var y = Math.Abs(x) > 25.0 ? 4.8f : z < -34.0 ? 3.8f : 1.05f * size;
                var spin = (row + col) % 4 == 0 ? (isKnot ? 0.42f : -0.35f) : 0f;
                Place(isKnot ? knot : sphere, new Vector3((float)x, y, (float)z), new Vector3(size), spin: spin);
            }
        }

        // Two half rings of twenty-four, high up and far away.
        for (var i = 0; i < 48; i++)
        {
            var (near, n) = (i < 24, i % 24);
            var angle = (n / 24.0) * Math.PI * 1.6 - Math.PI * 0.8;
            var distance = near ? 34.0 + (n % 3) * 4.5 : 48.0 + (n % 4) * 5.0;
            var size = (float)(near ? 2.1 + (n % 3) * 0.35 : 2.8 + (n % 3) * 0.5);
            var y = (float)(near ? 4.2 + (n % 4) * 1.6 : 6.5 + (n % 5) * 2.1);
            Place(
                i % 2 == 0 ? knot : sphere,
                new Vector3((float)(SimMath.Sin(angle) * distance), y, (float)(-22.0 - SimMath.Cos(angle) * distance * 0.85)),
                new Vector3(size),
                spin: i % 3 == 0 ? 0.25f : 0f);
        }
    }
}
