using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.VisibilityBuffer;
using static Icicle.Render.Tests.ScreenSpaceStage;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class SunShadowGpuTests
{
    /// <summary>From -X, 45 degrees up: a thing casts a shadow as long as it is high towards +X.</summary>
    private static readonly Vector3 ToSun = new(-1f, 1f, 0f);

    /// <summary>The visibility buffer, with pages in place of squares.</summary>
    private const string Pages = "pages";

    private static async Task<ScreenSpaceStage> FieldAsync(string path, params (string, object?)[] sun)
    {
        var stage = path == Pages
            ? await SunlitAsync(VisibilityBufferRenderer.PathId, ToSun, [("virtualShadows", 1u), .. sun])
            : await SunlitAsync(path, ToSun, sun);
        stage.Box("field", new(0f, -0.1f, -200f), new(100f, 0.1f, 250f), BuiltInShadingModels.Pbr, new(0.8f));
        return stage;
    }

    private static void AssertShade(string what, float shaded, float lit) =>
        Assert.True(shaded < 0.5f * lit && lit > 100f, $"{what}: {shaded} in the shadow, {lit} beside it.");

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    [InlineData(Pages)]
    public async Task ThingsFarAwayAndThinThingsNearByCastShadowsInOnePicture(string path)
    {
        await using var stage = await FieldAsync(path);
        stage.Box("tower", new(0f, 5f, -80f), new(2.5f, 5f, 2.5f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.Box("stick", new(-0.5f, 0.5f, -3f), new(0.02f, 0.5f, 0.02f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.LookFrom(new(0f, 6f, 0f), new(0f, 2f, -80f));
        var far = await stage.ShootAsync();
        AssertShade("The tower 80 m away", Pixel(far, stage.At(new(8f, 0f, -80f))).X, Pixel(far, stage.At(new(20f, 0f, -80f))).X);

        stage.LookFrom(new(0f, 1f, -2f), new(0f, 0f, -3f));
        var near = await stage.ShootAsync();
        AssertShade("The 4 cm stick", Pixel(near, stage.At(new(0f, 0f, -3f))).X, Pixel(near, stage.At(new(0f, 0f, -3.08f))).X);
        AssertShade("The 4 cm stick", Pixel(near, stage.At(new(0f, 0f, -3f))).X, Pixel(near, stage.At(new(0f, 0f, -2.92f))).X);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    [InlineData(Pages)]
    public async Task AShadowThatRunsIntoTheDistanceHasNoGapsAndFadesOutAtItsEnd(string path)
    {
        await using var stage = await FieldAsync(path, ("shadowDistance", 100f));
        stage.Box("wall", new(-6f, 3f, -200f), new(0.5f, 3f, 200f), BuiltInShadingModels.Pbr, new(0.8f));
        // The shadow lies from x = -5.5 to x = 0.5.
        foreach (var (lookAt, from, to) in new[] { (-10f, -6f, -20f), (-100f, -20f, -89f) })
        {
            stage.LookFrom(new(0f, 8f, 0f), new(0f, 0f, lookAt));
            var image = await stage.ShootAsync();
            for (var z = from; z > to; z -= 0.25f)
                AssertShade($"[{path}] {-z} m away", Pixel(image, stage.At(new(-2.5f, 0f, z))).X, Pixel(image, stage.At(new(3.5f, 0f, z))).X);
            if (to > -80f) continue;
            var (within, beyond) = (Pixel(image, stage.At(new(-2.5f, 0f, -85f))).X, Pixel(image, stage.At(new(-2.5f, 0f, -110f))).X);
            Assert.True(beyond > 2f * within, $"[{path}] The shadow is {within} at 85 m and {beyond} at 110 m, where none is drawn.");
        }
    }

    /// <summary>A square of 20 m that faces +Z, and a simplified version of it that is off by <paramref name="offset"/> towards +Z.</summary>
    private static BakedMesh Simplified(float offset, float radius)
    {
        var fine = Primitives.CreateQuad(20f, 20f);
        var coarse = (float[])fine.Positions.Clone();
        for (var i = 2; i < coarse.Length; i += 3) coarse[i] += offset;
        // Center and radius, those of the level above, own error, that of the level above, flags, pages.
        uint[] Level(float own, float above, uint flags) =>
            [0, 0, 0, F(radius), 0, 0, 0, F(radius), F(own), F(above), flags, 0xffff0000u];
        static uint F(float value) => BitConverter.SingleToUInt32Bits(value);
        return new BakedMesh
        {
            Bounds = [-10f, -10f, -1f, 10f, 10f, 1f],
            Sections = [new MeshSection(0, ClusterCount: 2, LeafClusterCount: 1)],
            BakedSections = [new BakedMeshSection("", 0, 2, 1)],
            Clusters = [0u, 0u, 4u, 2u, 4u, 6u, 4u, 2u],
            ClusterBounds = [.. fine.ClusterBounds, .. fine.ClusterBounds],
            ClusterLod = [.. Level(0f, MathF.Abs(offset), 0x100u), .. Level(MathF.Abs(offset), -1f, 0x201u)],
            ClusterVertices = [0u, 1u, 2u, 3u, 4u, 5u, 6u, 7u],
            ClusterTriangles = [.. fine.ClusterTriangles, .. fine.ClusterTriangles],
            Positions = [.. fine.Positions, .. coarse],
            Normals = [.. fine.Normals, .. fine.Normals],
            Attributes = [.. fine.Attributes, .. fine.Attributes],
            Uv1 = [.. fine.Uv1!, .. fine.Uv1!],
        };
    }

    [Theory]
    [InlineData(0u, 0.5f, 6f)]
    [InlineData(0u, 1.5f, 6f)]
    [InlineData(0u, 2.35f, 6f)]
    [InlineData(0u, -3f, 30f)]
    [InlineData(1u, 0.5f, 6f)]
    [InlineData(1u, 1.5f, 6f)]
    [InlineData(1u, 2.35f, 6f)]
    [InlineData(1u, -3f, 30f)]
    public async Task TheLevelOfDetailInTheShadowMapDoesNotShadeTheOneOnScreen(uint virtualShadows, float offsetInTexels, float eyeHeight)
    {
        await using var stage = await SunlitAsync(
            virtualShadows == 0u ? ForwardPlusRenderer.PathId : VisibilityBufferRenderer.PathId, ToSun,
            ("shadowDistance", 40f), ("shadowCascades", 1u), ("virtualShadows", virtualShadows));
        const float texel = 0.0362f;
        // From near by the detailed square is on screen, from high up the simplified one.
        stage.Place(Simplified(offsetInTexels * texel, offsetInTexels > 0f ? 15f : 0.1f), new(0f, 0f, -6f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.LookFrom(new(0f, eyeHeight, -5f), new(0f, 0f, -6f));
        var image = await stage.ShootAsync();
        foreach (var at in new Vector3[] { new(0f, 0f, -6f), new(-1.3f, 0f, -5f), new(1.7f, 0f, -8f) })
            Assert.True(Pixel(image, stage.At(at)).X > 140f, $"{offsetInTexels} texels: the square is {Pixel(image, stage.At(at))} at {at}.");
    }

    private static float Linear(float srgb) => MathF.Pow((srgb / 255f + 0.055f) / 1.055f, 2.4f);

    /// <summary>How much of the light reaches the points from <paramref name="from"/> to <paramref name="to"/>, by the pixels along the line, between a shaded and a lit point.</summary>
    private static List<(float At, float Reaching)> Profile(ScreenSpaceStage stage, RgbaImage image, Vector3 from, Vector3 to, Vector3 shaded, Vector3 lit)
    {
        var (dark, bright) = (Linear(Pixel(image, stage.At(shaded)).X), Linear(Pixel(image, stage.At(lit)).X));
        Assert.True(bright > dark + 0.2f, $"The shaded point is {dark}, the lit one {bright}.");
        var profile = new List<(float, float)>();
        var last = (-1, -1);
        for (var i = 0; i <= 1000; i++)
        {
            var at = stage.At(Vector3.Lerp(from, to, i / 1000f));
            if (at == last) continue;
            last = at;
            profile.Add((i / 1000f * Vector3.Distance(from, to), (Linear(Pixel(image, at).X) - dark) / (bright - dark)));
        }
        return profile;
    }

    /// <summary>The share of a disk on one side of a straight edge that is <paramref name="at"/> radii from its center.</summary>
    private static float DiskBeyond(float at)
    {
        var s = Math.Clamp(at, -1f, 1f);
        return 0.5f + (s * MathF.Sqrt(1f - s * s) + MathF.Asin(s)) / MathF.PI;
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, 2f, 0.05f)]
    [InlineData(ForwardPlusRenderer.PathId, 10f, 0.02f)]
    [InlineData(VisibilityBufferRenderer.PathId, 10f, 0.02f)]
    [InlineData(Pages, 2f, 0.05f)]
    [InlineData(Pages, 10f, 0.02f)]
    [InlineData(Pages, 25f, 0.01f)]
    [InlineData(Pages, 20f, 0.0093f)]
    [InlineData(ForwardPlusRenderer.PathId, 25f, 0.01f)]
    [InlineData(ForwardPlusRenderer.PathId, 20f, 0.0093f)]
    public async Task TheEdgeOfAShadowIsAsWideAsTheSunMakesItThatFarFromTheThing(string path, float height, float sourceAngle)
    {
        await using var stage = await FieldAsync(path, ("sourceAngle", sourceAngle));
        // Its top edge is above x = -height, so that the middle of the shadow's edge is at x = 0.
        stage.Box("wall", new(-height - 0.5f, height / 2f, -4f), new(0.5f, height / 2f, 40f), BuiltInShadingModels.Pbr, new(0.8f));
        // Across the light, then along the ground, which the light meets at 45 degrees.
        var radius = MathF.Tan(sourceAngle / 2f) * height * MathF.Sqrt(2f) * MathF.Sqrt(2f);
        stage.LookFrom(new(0f, 4f * radius + 0.3f, -3.99f), new(0f, 0f, -4f));
        var image = await stage.ShootAsync();
        var profile = Profile(stage, image, new(-2f * radius, 0f, -4f), new(2f * radius, 0f, -4f), new(-2.2f * radius, 0f, -4f), new(2.2f * radius, 0f, -4f));
        Assert.True(profile.Count > 100);
        for (var i = 0; i < profile.Count; i++)
        {
            var (at, reaching) = profile[i];
            var expected = DiskBeyond((at - 2f * radius) / radius);
            Assert.True(MathF.Abs(reaching - expected) < 0.1f, $"{at - 2f * radius} m from the middle of an edge {radius} m wide {reaching} of the light arrives, not {expected}.");
            if (i > 0) Assert.True(MathF.Abs(reaching - profile[i - 1].Reaching) < 0.05f, $"The light jumps from {profile[i - 1].Reaching} to {reaching} at {at}.");
        }
        // Along the edge nothing changes.
        foreach (var x in new[] { -0.6f, 0f, 0.6f })
        {
            var along = Profile(stage, image, new(x * radius, 0f, -4f - 2f * radius), new(x * radius, 0f, -4f + 2f * radius), new(-2.2f * radius, 0f, -4f), new(2.2f * radius, 0f, -4f));
            Assert.True(along.Max(p => p.Reaching) - along.Min(p => p.Reaching) < 0.05f, $"At {x} the light along the edge is from {along.Min(p => p.Reaching)} to {along.Max(p => p.Reaching)}.");
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(Pages)]
    public async Task TheShadowOfAStraightEdgeIsStraight(string path)
    {
        await using var stage = await FieldAsync(path);
        var roof = stage.Box("roof", default, new(10f, 0.1f, 40f), BuiltInShadingModels.Pbr, new(0.8f));
        // From below the roof straight down at the shadow of its edge.
        stage.LookFrom(new(0f, 6f, -8f), new(0f, 0f, -8f));
        foreach (var sourceAngle in new[] { 0.011f, 0.0155f })
        {
            stage.App.World.Insert(stage.Sun, LightingComponents.DirectionalLight.Init(
                ("intensity", 2f), ("castShadows", 1u), ("virtualShadows", path == Pages ? 1u : 0u), ("sourceAngle", sourceAngle)));
            // How far from square to the sun the edge is. The texels of the map are turned, so that those of buildings do not run along their
            // rows; the last one does, and only the width of the blur hides its steps.
            foreach (var (degrees, limit) in new[] { (2f, 0.1f), (8f, 0.1f), (-5f, 0.1f), (36f, 0.2f) })
            {
                var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, degrees * MathF.PI / 180f);
                var at = new Vector3(-10f, 10f, -8f) - Vector3.Transform(new(10f, 0f, 0f), turn);
                stage.App.World.Insert(roof, CoreComponents.Transform.Init(
                    ("translation", new[] { at.X, at.Y, at.Z }), ("rotation", new[] { turn.X, turn.Y, turn.Z, turn.W })));
                var edge = Edge(await stage.ShootAsync());
                Assert.True(edge.Count > 50, $"At {degrees} degrees only {edge.Count} rows show the edge.");
                var (row, middle) = (edge.Average(e => e.Row), edge.Average(e => e.Middle));
                var slope = edge.Sum(e => (e.Row - row) * (e.Middle - middle)) / edge.Sum(e => (e.Row - row) * (e.Row - row));
                var off = edge.Max(e => MathF.Abs(e.Middle - middle - slope * (e.Row - row))) / edge.Average(e => e.Width);
                Assert.True(off < limit, $"A sun of {sourceAngle}, {degrees} degrees: the edge is off by {off} of the width of its blur.");
            }
        }
    }

    /// <summary>Where each row of a picture is half as bright as it gets, and how many pixels it takes from 15 % to 85 % of that.</summary>
    private static List<(float Row, float Middle, float Width)> Edge(RgbaImage image)
    {
        var edge = new List<(float, float, float)>();
        for (var y = 40; y < image.Height - 40; y++)
        {
            var row = Enumerable.Range(0, image.Width).Select(x => Linear(Pixel(image, (x, y)).X)).ToArray();
            var (dark, bright) = (row.Min(), row.Max());
            float At(float share)
            {
                var level = dark + share * (bright - dark);
                var x = Enumerable.Range(1, row.Length - 1).First(x => row[x - 1] <= level != row[x] <= level);
                return x - 1 + (level - row[x - 1]) / (row[x] - row[x - 1]);
            }
            if (bright < 2f * dark) continue;
            var (from, middle, to) = (At(0.15f), At(0.5f), At(0.85f));
            if (MathF.Min(from, to) > 8f && MathF.Max(from, to) < image.Width - 8f) edge.Add((y, middle, MathF.Abs(to - from)));
        }
        return edge;
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(Pages)]
    public async Task ThinThingsCastEvenShadowsAndNoneAtAllHighUp(string path)
    {
        await using var stage = await FieldAsync(path);
        // Rods along Z, 2 cm wide. The sun's disk seems 1.9 cm wide from 2 m away, and 9 cm from 10 m.
        stage.Box("rod", new(-1.4f, 1.4f, -4f), new(0.01f, 0.01f, 3f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.Box("high rod", new(-9.8f, 10f, -4f), new(0.01f, 0.01f, 3f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.LookFrom(new(0.1f, 0.5f, -3.99f), new(0.1f, 0f, -4f));
        var image = await stage.ShootAsync();
        (Vector3 Shaded, Vector3 Lit) ends = (new(0f, 0f, -4f), new(-0.1f, 0f, -4f));
        var low = Profile(stage, image, new(0f, 0f, -4.2f), new(0f, 0f, -3.8f), ends.Shaded, ends.Lit);
        Assert.True(low.All(p => p.Reaching is > -0.15f and < 0.15f), $"Under the low rod the light is from {low.Min(p => p.Reaching)} to {low.Max(p => p.Reaching)}.");
        var high = Profile(stage, image, new(0.2f, 0f, -4.2f), new(0.2f, 0f, -3.8f), ends.Shaded, ends.Lit);
        Assert.True(high.Max(p => p.Reaching) - high.Min(p => p.Reaching) < 0.08f && high.Min(p => p.Reaching) > 0.5f, $"Under the high rod the light is from {high.Min(p => p.Reaching)} to {high.Max(p => p.Reaching)}.");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, 0u, 0f)]
    [InlineData(ForwardPlusRenderer.PathId, 0u, 0.0093f)]
    [InlineData(ForwardPlusRenderer.PathId, 0u, 0.05f)]
    [InlineData(VisibilityBufferRenderer.PathId, 1u, 0f)]
    [InlineData(VisibilityBufferRenderer.PathId, 1u, 0.0093f)]
    [InlineData(VisibilityBufferRenderer.PathId, 1u, 0.05f)]
    public async Task NothingShadesAnEmptyField(string path, uint virtualShadows, float sourceAngle)
    {
        await using var stage = await SunlitAsync(path, Vector3.Normalize(new(0.62f, 0.55f, 0.18f)), ("sourceAngle", sourceAngle), ("virtualShadows", virtualShadows));
        stage.Box("field", new(0f, -0.1f, -200f), new(100f, 0.1f, 250f), BuiltInShadingModels.Pbr, new(0.8f));
        for (var i = 0; i < 6; i++)
        {
            // The first square ends a few meters away.
            var eye = new Vector3(0.7f * i, 1.7f, -0.3f * i);
            stage.LookFrom(eye, eye + new Vector3(0f, -1.7f, -2f));
            var image = await stage.ShootAsync();
            var levels = Enumerable.Range(0, 256 * 256).Select(p => Pixel(image, (p % 256, p / 256)).X).ToArray();
            Assert.True(levels.Min() > levels.Max() - 12f, $"From {eye} the field is from {levels.Min()} to {levels.Max()}.");
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, "icicle.PointLight")]
    [InlineData(VisibilityBufferRenderer.PathId, "icicle.PointLight")]
    [InlineData(ForwardPlusRenderer.PathId, "icicle.SpotLight")]
    public async Task ALampCastsShadowsAsSoftAsItIsLarge(string path, string kind)
    {
        await using var stage = await SunlitAsync(path, ToSun, ("intensity", 0f), ("castShadows", 0u));
        stage.Box("field", new(0f, -0.1f, 0f), new(20f, 0.1f, 20f), BuiltInShadingModels.Pbr, new(0.8f));
        // From a lamp 4 m up, the edge of a plate 2 m up casts its shadow on the floor as far from the edge as the edge is from the lamp.
        stage.Box("plate", new(-2f, 2f, 0f), new(2f, 0.01f, 3f), BuiltInShadingModels.Pbr, new(0.8f));
        var down = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f);
        var component = kind == "icicle.PointLight" ? LightingComponents.PointLight : LightingComponents.SpotLight;
        var lamp = stage.App.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 0f, 4f, 0f }), ("rotation", new[] { down.X, down.Y, down.Z, down.W })));
        foreach (var radius in new[] { 0f, 0.02f, 0.04f })
        {
            stage.App.World.Insert(lamp, component.Init(("intensity", 30f), ("range", 12f), ("castShadows", 1u), ("sourceRadius", radius)));
            stage.LookFrom(new(0.05f, 0.4f, 0.01f), new(0.05f, 0f, 0f));
            var image = await stage.ShootAsync();
            // Lamp and floor are as far from the edge, so the blur has the size of the lamp.
            var profile = Profile(stage, image, new(-0.15f, 0f, 0f), new(0.15f, 0f, 0f), new(-0.15f, 0f, 0f), new(0.15f, 0f, 0f));
            foreach (var (at, reaching) in profile)
            {
                var x = at - 0.15f;
                var expected = radius == 0f ? (x < 0f ? 0f : 1f) : DiskBeyond(x / radius);
                if (radius > 0f || MathF.Abs(x) > 0.02f) Assert.True(MathF.Abs(reaching - expected) < 0.15f, $"[{path}] {kind} of {radius} m: {x} m from the edge {reaching} of the light arrives, not {expected}.");
            }
        }
    }
}
