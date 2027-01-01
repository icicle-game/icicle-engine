using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Net;
using Icicle.Render;
using Icicle.Render.Materials;
using Icicle.Vrm;

namespace Icicle.Cli.Tests;

/// <summary>The engine in a game for several players that goes back over its Steps.</summary>
public sealed class WentBackTests
{
    private sealed class Host : IHost
    {
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
    }

    /// <summary>
    /// A System that takes something of this machine either belongs to it alone, and is one of <see cref="SharedWorld.LocalSystemsOf"/>:
    /// then it runs once in each tick and writes nothing that the others have. Or it runs again with everything else, and what it takes
    /// must not change the World. Whoever adds one decides that here.
    /// </summary>
    [Fact]
    public async Task EachSystemOfTheEngineIsKnownToBeOfThisMachineOrOfAll()
    {
        await using var app = App.Create(new AppOptions([.. CliEnginePlugins.Default.AlwaysOn, .. CliEnginePlugins.Default.Optional.Select(static plugin => PluginRef.From(plugin))], new Host()));
        var local = SharedWorld.LocalSystemsOf(app.Registry);
        // What goes back with the World is the same for all, but for what holds the input and the picture.
        string[] ofThisMachine = ["icicle.InputFrame", "icicle.InputState", "icicle.LocalPlayer", "icicle.RenderViews", "icicle.net.LocalInput"];
        var ofAll = app.GetScheduleReport().Schedules.Where(static schedule => schedule.Id is not (CoreSchedules.Extract or CoreSchedules.Render)).SelectMany(static schedule => schedule.Systems)
            .Where(system => !local.Contains(system.Id) && app.Registry.GetEntry(SystemDefinition.Kind, system.Id)!.Value.Params.Values.Any(param =>
                param.Kind == SystemParamKind.World || (param.Resource is { } resource && SharedWorld.IsOfThisMachine(resource) && (!resource.GoesBack || ofThisMachine.Contains(resource.Id)))));
        Assert.Equal(
        [
            "icicle.animation.endInvalidPreview",
            "icicle.applyAssetLoads",
            // It hands on what the player is told.
            "icicle.audio.step",
            // They lay the picture over the World, and it is taken off at the end of every Step.
            "icicle.cutscene.camera", "icicle.cutscene.figures", "icicle.cutscene.keys",
            "icicle.cutscene.step",
            "icicle.followCamera",
            "icicle.net.seal",
            // It says what is new since the last picture, which is the last tick alone.
            "icicle.particles.step",
            // By the variables of the Dev Console, which are for one who tries something out.
            "icicle.physics.prepare", "icicle.physics.volumes",
            "icicle.plants.trunks", "icicle.spawnSceneInstances", "icicle.stateTree.step", "icicle.streaming.update", "icicle.terrain.ground",
            "icicle.tiles.colliders", "icicle.tiles.sprites", "icicle.water.float",
        ], ofAll.Select(static system => system.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AFaceThatColoursGoesOnWithoutWaitingForTheOthers()
    {
        var act = new Action<World>[1];
        await using var app = App.Create(new AppOptions(
        [
            TransformPlugin.Instance, VisibilityPlugin.Plugin, RenderAssetsPlugin.Plugin, MeshRendererPlugin.Plugin, VrmPlugin.Instance, VrmMaterialsPlugin.Plugin,
            new PluginDefinition("test", register: [SystemDefinition.Define("test.act", on: CoreSchedules.Update, run: (World world) => act[0]?.Invoke(world))]),
        ], new Host()));
        await app.StartAsync();
        var retakes = app.GoOver(8, SharedWorld.LocalSystemsOf(app.Registry).Contains, static _ => false);
        var skin = app.Assets.Create("icicle.material:#skin", MaterialData.Create(BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?> { ["baseColorFactor"] = new JsonArray(0f, 0f, 0f, 1f) }));
        var flat = new VrmRangeMap(1f, 1f);
        var figure = app.Assets.Create("icicle.vrm:#figure", new VrmModelData(
            [new VrmExpression("blush", false, "none", "none", "none", [], [new VrmMaterialColorBind("icicle.material:#skin", "color", [1f, 0f, 0f, 1f])], [])],
            new Dictionary<string, uint>(), new VrmLookAtConfig("bone", Vector3.Zero, flat, flat, flat, flat)));
        var face = app.World.Spawn(new Transform(), VrmComponents.Model.Init(("vrm", figure)), new MeshRenderer { Material = skin });
        app.World.Insert(face, VrmComponents.Expressions.Init(("weights", new float[VrmComponents.MaxExpressions])));
        void Blush(float how) => act[0] = world =>
        {
            var weights = new float[VrmComponents.MaxExpressions];
            weights[0] = how;
            world.Insert(face, VrmComponents.Expressions.Init(("weights", weights)));
        };
        float Red() => app.World.Get<MaterialOverrides>(face) is var overrides && app.Assets.GetData<MaterialData>(overrides.To[0]) is { } own ? own.Params["baseColorFactor"]![0]!.GetValue<float>() : float.NaN;

        Blush(0.1f);
        for (var i = 0; i < 3; i++) retakes.Step(1.0 / 60, draw: true, Take.Final);
        Assert.Equal(0.1f, Red(), 0.001f);
        for (var i = 2; i < 9; i++)
        {
            Blush(i / 10f);
            Assert.True(retakes.Step(1.0 / 60, draw: true, Take.Guess));
        }
        Assert.Equal(0.7f, Red(), 0.001f);
    }
}
