using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Cutscenes;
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

    private static App Create(params PluginDefinition[] more) =>
        App.Create(new AppOptions([.. CliEnginePlugins.Default.AlwaysOn, .. CliEnginePlugins.Default.Optional.Select(static plugin => PluginRef.From(plugin)), .. more], new Host()));

    /// <summary>
    /// A System that takes something of this machine, or the whole World, either belongs to this machine alone: then it runs once in each
    /// tick and writes nothing that the others have. Or it runs again with everything else, and what it takes of this machine must not
    /// change the World. Whoever adds one decides that, and says it here and, where it does not follow from what the System takes, in its definition.
    /// </summary>
    [Fact]
    public async Task EachSystemOfTheEngineIsKnownToBeOfThisMachineOrOfAll()
    {
        await using var app = Create(StoragePlugin.Instance);
        Assert.Equal(
        [
            "icicle.animation.endInvalidPreview",
            "icicle.applyAssetLoads",
            "icicle.audio.hear: this machine",
            // It hands on what the player is told.
            "icicle.audio.step",
            "icicle.audio.syncClock: this machine",
            "icicle.console.input: this machine",
            // They lay the picture over the World, and it is taken off at the end of every Step.
            "icicle.cutscene.camera", "icicle.cutscene.figures", "icicle.cutscene.keys",
            "icicle.cutscene.step",
            "icicle.followCamera",
            "icicle.input.drain: this machine",
            "icicle.input.step: this machine",
            "icicle.net.seal",
            // It says what is new since the last picture, which is the last tick alone.
            "icicle.particles.step",
            // By the variables of the Dev Console, which are for one who tries something out.
            "icicle.physics.begin", "icicle.physics.prepare", "icicle.physics.volumes",
            "icicle.plants.trunks", "icicle.spawnSceneInstances", "icicle.stateTree.step",
            "icicle.storage.report: this machine",
            "icicle.streaming.update", "icicle.terrain.ground",
            "icicle.tiles.colliders", "icicle.tiles.sprites",
            "icicle.ui.input: this machine",
            "icicle.views.stepStart: this machine",
            "icicle.vrm.materials.show: this machine",
            "icicle.water.float",
        ], app.GetScheduleReport().Schedules.Where(static schedule => schedule.Id is not (CoreSchedules.Extract or CoreSchedules.Render)).SelectMany(static schedule => schedule.Systems)
            .Select(system => app.Registry.GetEntry(SystemDefinition.Kind, system.Id)!.Value)
            .Where(static system => system.IsLocal || system.TakesLocal is not null || system.Params.Values.Any(static param => param.Kind == SystemParamKind.World))
            .Select(static system => system.IsLocal ? $"{system.Id}: this machine" : system.Id).Order(StringComparer.Ordinal));
    }

    /// <summary>It follows from the Steps, so each player has the same of it.</summary>
    [Fact]
    public async Task ASystemMayMoveTheWorldByWhatACutsceneShows()
    {
        await using var app = App.Create(new AppOptions([PluginRef.From(NetPlugin.Instance), CutscenePlugin.Instance, new PluginDefinition("game", register:
            [SystemDefinition.Define("game.wait", on: CoreSchedules.Update, run: static (CutsceneNow now, Query<Mut<Transform>> places) => { })])], new Host()));
        Assert.Empty(SharedWorld.Check(app.Registry));
    }

    /// <summary>A game with a face that an expression turns red.</summary>
    private static async Task<(App App, Action<float> Blush, Func<float> Red)> ShowFaceAsync()
    {
        var act = new Action<World>[1];
        var app = App.Create(new AppOptions(
        [
            TransformPlugin.Instance, VisibilityPlugin.Plugin, RenderAssetsPlugin.Plugin, MeshRendererPlugin.Plugin, VrmPlugin.Instance, VrmMaterialsPlugin.Plugin,
            new PluginDefinition("test", register: [SystemDefinition.Define("test.act", on: CoreSchedules.Update, run: (World world) => act[0]?.Invoke(world))]),
        ], new Host()));
        await app.StartAsync();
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
        // As the renderer sees it, which is no System.
        float Red() => app.World.Get<MaterialOverrides>(face) is var overrides && app.Assets.GetData<MaterialData>(overrides.To[0]) is { } own ? own.Params["baseColorFactor"]![0]!.GetValue<float>() : float.NaN;
        return (app, Blush, Red);
    }

    [Fact]
    public async Task AFaceThatColoursGoesOnWithoutWaitingForTheOthers()
    {
        var (app, blush, red) = await ShowFaceAsync();
        await using var closing = app;
        var retakes = app.GoOver(8);
        blush(0.1f);
        for (var i = 0; i < 3; i++) retakes.Step(new(1.0 / 60));
        Assert.Equal(0.1f, red(), 0.001f);
        for (var i = 2; i < 9; i++)
        {
            blush(i / 10f);
            Assert.True(retakes.Step(new(1.0 / 60) { Take = Take.Guess }));
        }
        Assert.Equal(0.7f, red(), 0.001f);
    }

    /// <summary>The machines compare their Worlds, and one that had guessed something else shows another colour for a while.</summary>
    [Fact]
    public async Task AFaceThatColouredByAWrongGuessIsTheSameInTheWorld()
    {
        var ((app, blush, red), (sure, blushThere, _)) = (await ShowFaceAsync(), await ShowFaceAsync());
        await using var closing = app;
        await using var closingThere = sure;
        var (retakes, retakesThere) = (app.GoOver(8), sure.GoOver(8));
        void Both(Take take)
        {
            Assert.True(retakes.Step(new(1.0 / 60) { Take = take }));
            Assert.True(retakesThere.Step(new(1.0 / 60)));
            Assert.Equal(WorldHasher.Compute(sure.World).Hash, WorldHasher.Compute(app.World).Hash);
        }
        blush(0.1f);
        blushThere(0.1f);
        for (var i = 0; i < 3; i++) Both(Take.Final);

        var certain = retakes.Capture(null);
        blush(0.9f);
        for (var i = 0; i < 3; i++) Assert.True(retakes.Step(new(1.0 / 60) { Take = Take.Guess }));
        Assert.Equal(0.9f, red(), 0.001f);
        retakes.GoBack(certain);
        blush(0.2f);
        blushThere(0.2f);
        for (var i = 0; i < 3; i++) Both(Take.Again);
        for (var i = 0; i < 2; i++) Both(Take.Final);
        Assert.Equal(0.2f, red(), 0.001f);
    }
}
