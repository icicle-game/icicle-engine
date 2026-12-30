using System.Text.Json;
using System.Text.RegularExpressions;

namespace Icicle.Cli.Tests;

/// <summary>What becomes of the light baked into a Scene in one App when other Apps open that Scene.</summary>
public sealed class BakedLightingTests : IDisposable
{
    private const string Scene = "Assets/Scenes/main.scene";
    private const string Lighting = "Assets/Scenes/main.lighting";
    private const string Look = """

        [[steps]]
        frame = 40
        call = "lightmap.stats"
        [steps.expect]
        atlasCount = {0}
        bakedEntities = {1}

        [[steps]]
        frame = 40
        call = "lightmap.sample_probe"
        [steps.params]
        position = [0, 1, 1]
        [steps.expect]
        hasProbes = {2}
        """;

    private readonly string _temp = Directory.CreateTempSubdirectory("icicle-baked-light-").FullName;
    private string _project;

    public BakedLightingTests() => _project = Path.Combine(_temp, "Game");

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    /// <summary>The Project of the 3D template with a floor and a cube that take part in a bake, and a mirror beside a Reflection Probe.</summary>
    private async Task CreateAsync()
    {
        using var output = new StringWriter();
        Assert.True(await CliApp.RunAsync(["new", _project, "--template", "3d"], new CliIo(output, output)) == 0, output.ToString());
        await File.WriteAllTextAsync(At("Assets/Materials/Mirror.material"), """
            id = "t34mb1c2d3"
            shadingModel = "icicle.pbr@2"

            [params]
            baseColorFactor = [0.9, 0.9, 0.9, 1.0]
            metallicFactor = 1.0
            roughnessFactor = 0.05
            """);
        await File.AppendAllTextAsync(At("Assets/Models/blocks.glb.import"), "lightmapUvs = true\n");
        var scene = await File.ReadAllTextAsync(At(Scene));
        const string mesh = "[entities.components.\"icicle.MeshRenderer\"]";
        await File.WriteAllTextAsync(At(Scene), scene
            .Replace("[entities.components.\"game.Spin\"]\nspeed = 0.8\n\n", "", StringComparison.Ordinal)
            .Replace("\"game.Spin\" = 1\n", "\"icicle.LightmapStatic\" = 1\n\"icicle.ReflectionProbe\" = 1\n", StringComparison.Ordinal)
            .Replace(mesh, "[entities.components.\"icicle.LightmapStatic\"]\n\n" + mesh, StringComparison.Ordinal) + """

            [[entities]]
            id = "mirror"
            [entities.components."icicle.MeshRenderer"]
            mesh = "icicle.mesh:t33me5h7bk#mesh/Cube"
            material = "icicle.material:t34mb1c2d3"
            [entities.components."icicle.Transform"]
            translation = [1.6, 0.5, 0.6]
            scale = [0.8, 0.8, 0.8]

            [[entities]]
            id = "probe"
            [entities.components."icicle.ReflectionProbe"]
            halfExtents = [6.0, 4.0, 6.0]
            [entities.components."icicle.Transform"]
            translation = [1.6, 1.4, 0.6]
            """);
    }

    private string At(string path) => Path.Combine(_project, path);

    /// <param name="moved">Whether the cube is elsewhere in this bake, so that nothing of it is as before.</param>
    private static string Bake(int samples = 8, bool save = true, bool moved = false) => (moved ? """

        [[steps]]
        frame = 2
        call = "world.mutate_components"
        [steps.params]
        entity = "cube"
        [steps.params.components."icicle.Transform"]
        translation = [1.2, 0.75, -0.6]
        """ : "") + $$"""


        [[steps]]
        frame = 4
        call = "lightmap.bake"
        [steps.params]
        scene = "{{Scene}}"
        samples = {{samples}}
        atlasSize = 64
        bakeDirect = true

        [[steps]]
        frame = 4
        call = "render.bake_reflection_probes"
        [steps.params]
        scene = "{{Scene}}"
        faceSize = 32
        """ + (save ? $$"""


        [[steps]]
        frame = 5
        call = "scene.save"
        [steps.params]
        path = "{{Scene}}"
        """ : "");

    /// <summary>Runs the Project for 40 frames and answers how the picture of the last looks, the World Hash and what the log says.</summary>
    private async Task<(string Pixels, string Hash, string Log)> RunAsync(string script, params string[] flags)
    {
        var file = Path.Combine(_temp, "steps.run");
        await File.WriteAllTextAsync(file, "format = \"icicle.run@1\"\n" + script);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await CliApp.RunAsync(["run", _project, "--adapter", "software", "--script", file, "--frames", "40", "--shot", "40",
            "--out", Path.Combine(_temp, "out"), "--config", "icicle.render={\"width\":320,\"height\":180}", .. flags], new CliIo(stdout, stderr));
        using var result = JsonDocument.Parse(stdout.ToString());
        Assert.True(code == 0, $"{result.RootElement.GetProperty("expects")} {result.RootElement.GetProperty("errors")} {stderr}");
        return (result.RootElement.GetProperty("shots")[0].GetProperty("pixelHash").GetString()!, result.RootElement.GetProperty("worldHash").GetString()!, stderr.ToString());
    }

    private static string Looks(int atlases, int entities, bool probes) =>
        Look.Replace("{0}", $"{atlases}").Replace("{1}", $"{entities}").Replace("{2}", probes ? "true" : "false");

    [Fact]
    public async Task LightBakedIntoASceneIsThereWhenItIsOpenedAgainPlayedAndPacked()
    {
        await CreateAsync();
        var (bare, _, _) = await RunAsync(Looks(0, 0, false), "--mode", "edit");
        // The floor alone fills one atlas of 64 texels, so the cube is in a second.
        var (baked, hash, _) = await RunAsync(Bake() + Looks(2, 2, true), "--mode", "edit");
        Assert.NotEqual(bare, baked);

        var opened = await RunAsync(Looks(2, 2, true), "--mode", "edit");
        Assert.Equal((baked, hash, ""), opened);
        Assert.Equal(baked, (await RunAsync(Looks(2, 2, true), "--mode", "play")).Pixels);

        // What a published Game carries: the packed Assets, and beside them its code.
        using var output = new StringWriter();
        var packed = Path.Combine(_temp, "Packed");
        Assert.True(await CliApp.RunAsync(["bake", _project, "--out", packed], new CliIo(output, output)) == 0, output.ToString());
        Directory.Move(At("Src"), Path.Combine(packed, "Src"));
        await File.WriteAllTextAsync(Path.Combine(packed, "project.icicle"), (await File.ReadAllTextAsync(At("project.icicle"))).Replace("icicle.script:ky63xbsjc3", "icicle.script:Src/Game.cs", StringComparison.Ordinal));
        _project = packed;
        Assert.Equal(baked, (await RunAsync(Looks(2, 2, true), "--mode", "play", "--baked")).Pixels);
    }

    [Fact]
    public async Task ASceneNotSavedWithTheLastBakeShowsNoneOfItAndSaysOnceToBakeAgain()
    {
        await CreateAsync();
        var bare = (await RunAsync(Looks(0, 0, false), "--mode", "edit")).Pixels;
        await RunAsync(Bake(), "--mode", "edit");
        await RunAsync(Bake(samples: 4, moved: true, save: false), "--mode", "edit");

        var (pixels, _, log) = await RunAsync(Looks(0, 0, false), "--mode", "play");
        Assert.Equal(bare, pixels);
        Assert.Equal(1, Regex.Count(log, "Baked lightmaps and Light Probes are not shown.*Bake them again"));
        Assert.Equal(1, Regex.Count(log, "Baked Reflection Probes are not shown.*Bake them again"));
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("missing")]
    public async Task ALightingFileThatCannotBeReadIsNamedAndTheSceneIsDrawnWithoutIt(string how)
    {
        await CreateAsync();
        var bare = (await RunAsync(Looks(0, 0, false), "--mode", "edit")).Pixels;
        await RunAsync(Bake(), "--mode", "edit");
        var (baked, hash, _) = await RunAsync(Looks(2, 2, true), "--mode", "play");
        Assert.NotEqual(bare, baked);
        var bytes = await File.ReadAllBytesAsync(At(Lighting));
        bytes[bytes.Length / 2] ^= 1;
        if (how == "damaged") await File.WriteAllBytesAsync(At(Lighting), bytes);
        else File.Delete(At(Lighting));

        // The light is no part of what a Game computes with.
        var (pixels, withoutIt, log) = await RunAsync(Looks(0, 0, false), "--mode", "play");
        Assert.Equal((bare, hash), (pixels, withoutIt));
        Assert.True(Regex.IsMatch(log, @"could not be loaded.*Scenes/main\.lighting"), log);
        Assert.DoesNotContain("not shown", log);
    }
}
