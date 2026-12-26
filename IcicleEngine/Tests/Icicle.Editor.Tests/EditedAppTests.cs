using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Editor.Selection;
using Icicle.Editor.Timeline;
using Icicle.Importers;
using Icicle.Render;
using Icicle.Render.Materials;
using Icicle.Render.Extract;
using Icicle.UI;
using static Icicle.Editor.Tests.EditedApp;

namespace Icicle.Editor.Tests;

/// <summary>Editing Assets of a running App, end to end but for the screen.</summary>
public sealed class EditedAppTests
{
    private const string Wood = "Assets/Wood.material";

    private static readonly PluginDefinition Render = new("icicle.testRender", requires: [RenderAssetsPlugin.Plugin],
        register: [RenderPlugin.ShadingModelsMethod, GltfImporter.Definition, .. MaterialMappers.All]);

    private static Dictionary<string, string> Project() => new()
    {
        ["Assets/Hill.terrain"] = "format = \"icicle.terrain@1\"\nseed = 7\nsamples = [[0, 0, 2.5]]\n",
        ["Assets/Level.tilemap"] = "format = \"icicle.tilemap@1\"\nwidth = 12\nheight = 9\nlayers = [\"ground\"]\ncells = [[0, 1, 1, 3]]\n",
        ["Assets/Door.logic"] = TomlEmitter.Emit(LogicGraph.ScoringGate(2).ToJson()),
        ["Assets/Tri.gltf.import"] = "id = \"t222222222\"\n",
        ["Assets/Tri.gltf"] = """
            {
              "asset": { "version": "2.0" },
              "scene": 0, "scenes": [{ "nodes": [0] }], "nodes": [{ "name": "Tri", "mesh": 0 }],
              "materials": [{ "name": "Paint" }],
              "meshes": [{ "name": "Tri", "primitives": [{ "attributes": { "POSITION": 0 }, "material": 0 }] }],
              "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 0] }],
              "bufferViews": [{ "buffer": 0, "byteLength": 36 }],
              "buffers": [{ "byteLength": 36, "uri": "data:application/octet-stream;base64,AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAgD8AAAAA" }]
            }
            """,
        [Wood] = """
            id = "m111111111"
            shadingModel = "icicle.pbr@2"

            [params]
            baseColorFactor = [1.0, 0.5, 0.25, 1.0]
            metallicFactor = 0.75

            """,
    };

    private static InspectorPanel Inspector(EditedApp edited, Func<string?> asset)
    {
        InspectorPanel panel = null!;
        return panel = new InspectorPanel(new InspectorPanelOptions(
            Main: edited.Main, Assets: edited.Assets, World: () => edited.Main,
            Selection: () => edited.Selection.Current, Asset: asset,
            Fields: new EditorFields(new FieldsOptions(() => { }, () => null)),
            Menus: new CorePanelTestHarness.StubMenuController(), Surface: () => null,
            Rebuild: () => { }, Now: () => edited.Now));
    }

    [Fact]
    public async Task ChangingAMaterialsShadingModelKeepsItsOtherParamsAndUndoBringsBackAll()
    {
        await using var edited = await EditedApp.StartAsync(Project(), Render);
        var panel = Inspector(edited, () => Wood);
        UiNode Panel() => panel.Build(Context());
        void Frame() => panel.Frame(default);
        MaterialData? Shown() => edited.App.Assets.Lookup($"icicle.material:{Wood}") is { } handle ? edited.App.Assets.GetData<MaterialData>(handle) : null;
        var before = TomlParser.Parse(edited.Text(Wood)).ToJsonString();

        await edited.UntilAsync(() => Find(Panel(), $"{Wood}/shadingModel") is not null, Frame);
        Assert.Contains("0.75", TextOf(Find(Panel(), $"{Wood}/params/metallicFactor")), StringComparison.Ordinal);

        Click(Find(Find(Panel(), $"{Wood}/shadingModel"), "select"));
        Click(Find(Find(Panel(), $"{Wood}/shadingModel"), $"icicle.unlit@{BuiltInShadingModels.Unlit.Version}"));
        await edited.UntilAsync(() => Shown()?.ShadingModel == "icicle.unlit" && edited.Main.Undo.CanUndo, Frame);
        var unlit = TomlParser.Parse(edited.Text(Wood));
        Assert.Equal("m111111111", unlit["id"]!.GetValue<string>());
        Assert.Equal("[1,0.5,0.25,1]", unlit["params"]!["baseColorFactor"]!.ToJsonString());

        Assert.NotNull(await edited.Main.Undo.UndoAsync());
        await edited.UntilAsync(() => Shown()?.ShadingModel == "icicle.pbr", Frame);
        Assert.Equal(before, TomlParser.Parse(edited.Text(Wood)).ToJsonString());
    }

    [Fact]
    public async Task AnOpenMaterialFollowsAnEditFromOutsideAndANewFileAppears()
    {
        await using var edited = await EditedApp.StartAsync(Project(), Render);
        var panel = Inspector(edited, () => Wood);
        string Metallic() => TextOf(Find(panel.Build(Context()), $"{Wood}/params/metallicFactor"));
        void Frame()
        {
            edited.Assets.Frame(edited.Now);
            panel.Frame(default);
        }
        await edited.UntilAsync(() => Metallic().Contains("0.75", StringComparison.Ordinal), Frame);

        edited.Files.SetText(Wood, edited.Text(Wood).Replace("0.75", "0.25", StringComparison.Ordinal));
        edited.Files.SetText("Assets/Stone.material", "shadingModel = \"icicle.pbr@2\"\n");
        edited.Files.NotifyChanged(Wood, "Assets/Stone.material");

        await edited.UntilAsync(() => Metallic().Contains("0.25", StringComparison.Ordinal), Frame);
        await edited.UntilAsync(() => edited.Assets.IdOf("Assets/Stone.material") is not null, Frame);
    }

    [Theory]
    [InlineData("Assets/Hill.terrain", "Assets/Hill.terrain/radius")]
    [InlineData("Assets/Level.tilemap", "Assets/Level.tilemap/layer")]
    [InlineData("Assets/Door.logic", "logic-step")]
    public async Task TheInspectorOpensAnAuthoredFile(string path, string shows)
    {
        await using var edited = await EditedApp.StartAsync(Project(), Render, LogicPlugin.Instance);
        var panel = Inspector(edited, () => path);

        await edited.UntilAsync(() => Find(panel.Build(Context()), shows) is not null, () => panel.Frame(default));
    }

    [Fact]
    public async Task ThePickerOffersWhatAModelImportsToAndTakesAPastedPathOrId()
    {
        await using var edited = await EditedApp.StartAsync(Project(), Render);

        var mesh = Assert.Single(await edited.Assets.RefsOfAsync("icicle.mesh"));
        Assert.StartsWith("icicle.mesh:t222222222#", mesh, StringComparison.Ordinal);
        Assert.Equal(["icicle.material:m111111111", "icicle.material:t222222222#material/Paint"], (await edited.Assets.RefsOfAsync("icicle.material")).Order());

        Assert.Equal("icicle.material:m111111111", await edited.Assets.RefFromAsync("icicle.material", Wood));
        Assert.Equal("icicle.material:m111111111", await edited.Assets.RefFromAsync("icicle.material", "m111111111"));
        Assert.Equal(mesh, await edited.Assets.RefFromAsync("icicle.mesh", "Assets/Tri.gltf"));
    }

    [Fact]
    public async Task TheTimelineShowsAModelsKeysAndEditsACopyThatHoldsThemAll()
    {
        // Bone moves and grows with the clip Wave: three keys of one Channel and two of the other.
        float[] numbers = [0, .5f, 1, /* moves */ 0, 0, 0, 1, 2, 3, 4, 5, 6, /* at */ 0, 1, /* grows */ 1, 1, 1, 2, 2, 2];
        var files = new Dictionary<string, string>
        {
            ["Assets/Rig.gltf"] = $$"""
                {
                  "asset": { "version": "2.0" },
                  "scene": 0, "scenes": [{ "nodes": [0] }], "nodes": [{ "name": "Rig", "children": [1] }, { "name": "Bone" }],
                  "animations": [{
                    "name": "Wave",
                    "samplers": [{ "input": 0, "output": 1 }, { "input": 2, "output": 3 }],
                    "channels": [
                      { "sampler": 0, "target": { "node": 1, "path": "translation" } },
                      { "sampler": 1, "target": { "node": 1, "path": "scale" } }
                    ]
                  }],
                  "accessors": [
                    { "bufferView": 0, "componentType": 5126, "count": 3, "type": "SCALAR", "min": [0], "max": [1] },
                    { "bufferView": 0, "byteOffset": 12, "componentType": 5126, "count": 3, "type": "VEC3" },
                    { "bufferView": 0, "byteOffset": 48, "componentType": 5126, "count": 2, "type": "SCALAR", "min": [0], "max": [1] },
                    { "bufferView": 0, "byteOffset": 56, "componentType": 5126, "count": 2, "type": "VEC3" }
                  ],
                  "bufferViews": [{ "buffer": 0, "byteLength": 80 }],
                  "buffers": [{ "byteLength": 80, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(MemoryMarshal.AsBytes(numbers.AsSpan()))}}" }]
                }
                """,
        };
        await using var edited = await EditedApp.StartAsync(files, Render, AnimationPlugin.Instance);
        var world = edited.App.World;
        var wave = edited.App.Assets.Load("icicle.animationClip:Assets/Rig.gltf#animation/Wave");
        var hero = world.Spawn(CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init(("clip", new object[] { wave, 0u, 0u, 0u })),
            SceneComponents.SceneInstance.Init(("scene", edited.App.Assets.Load("icicle.scene:Assets/Rig.gltf#scene"))));
        edited.Selection.Set(SelectionOps.Of(["hero"]));

        UiSurface? surface = null;
        var panel = new TimelinePanel(new TimelineOptions(
            edited.Main, edited.Assets, CorePanelTestHarness.Play(edited.Main, edited.Main), () => edited.Selection.Current,
            () => surface, _ => { }, () => { }, () => { }));
        panel.Register(edited.Commands);
        var tree = new UiTree(ui => panel.Build(Context()), width: 640, height: 220);
        surface = new UiSurface(tree);
        void Frame()
        {
            edited.Assets.Frame(edited.Now);
            panel.Frame(default);
            tree.Invalidate();
            tree.Build();
            tree.Layout();
        }
        int Keys(int track) => Find(tree.FindKey($"track-{track}")?.Node, "lane")?.Children?.Count ?? 0;
        float[] Bone() => (float[])world.Get(world.Children(world.Children(hero)[0])[0], CoreComponents.Transform)!["translation"]!;
        Task UntilOffered(string command) =>
            edited.UntilAsync(() => edited.Commands.Get(command)!.Enabled!(edited.Commands.CreateContext(CommandSource.Protocol, false)) is null, Frame);

        await edited.UntilAsync(() => Keys(0) == 2 && Keys(1) == 3, Frame);
        await edited.RunAsync("timeline.seek", new() { ["time"] = 0.25 });
        await edited.UntilAsync(() => world.Children(hero).Count > 0 && Bone() is [.5f, 1f, 1.5f], Frame);

        await edited.RunAsync("timeline.make-editable");
        var copy = panel.State().Clip!;
        var path = edited.Assets.PathOf(copy)!;
        Assert.Equal("Assets/Rig-Wave.anim", path);
        JsonArray Channels() => TomlParser.Parse(edited.Text(path))["channels"]!.AsArray();
        string Move() => $"{Channels()[1]!["times"]!.ToJsonString()} {Channels()[1]!["values"]!.ToJsonString()}";
        var bone = AnimationCodec.TargetId("Rig/Bone").ToString(CultureInfo.InvariantCulture);
        Assert.Equal(["scale", "translation"], Channels().Select(static c => c!["path"]!.GetValue<string>()));
        Assert.All(Channels(), c => Assert.Equal(bone, c!["target"]!.ToJsonString()));
        Assert.Equal("[0,0.5,1] [0,0,0,1,2,3,4,5,6]", Move());

        // The AnimationPlayer plays the copy now, and the Timeline shows it.
        await UntilOffered("timeline.add-key");
        Assert.Equal(edited.App.Assets.Lookup(copy), (uint)((System.Collections.IList)world.Get(hero, AnimationComponents.AnimationPlayer)!["clip"]!)[0]!);
        await edited.RunAsync("timeline.seek", new() { ["time"] = 0.2 });
        await edited.RunAsync("timeline.add-key");
        Assert.Equal("[0,0.2,0.5,1] [0,0,0,0.4,0.8,1.2,1,2,3,4,5,6]", Move());
        Assert.Equal("[0,0.2,1]", Channels()[0]!["times"]!.ToJsonString());
        await edited.UntilAsync(() => Keys(0) == 3 && Keys(1) == 4, Frame);

        Assert.NotNull(await edited.Main.Undo.UndoAsync());
        Assert.Equal("[0,0.5,1] [0,0,0,1,2,3,4,5,6]", Move());
    }

    [Fact]
    public async Task DeletingAnAssetOthersUseIsAskedAboutWithTheirNames()
    {
        var files = Project();
        files["Assets/Set/Room.scene"] = """
            id = "r111111111"
            format = "icicle.scene@1"

            [[entities]]
            id = "wall"
            [entities.components."icicle.MeshRenderer"]
            material = "icicle.material:m111111111"
            """;
        files["Assets/Set/Bare.material"] = "shadingModel = \"icicle.pbr@2\"\n";
        await using var edited = await EditedApp.StartAsync(files, Render);
        var panel = new AssetsPanel(new AssetsPanelOptions(
            Main: edited.Main, Assets: edited.Assets, Messages: () => MessageCatalog.EnUs, Surface: () => null,
            Menus: new CorePanelTestHarness.StubMenuController(), Rebuild: () => { }, RequestFrame: () => { }, Toast: edited.Services.Toast));
        panel.Register(edited.Commands);
        string? warning = null;
        var answer = false;
        edited.Services.OnQuickPick = asked =>
        {
            warning = ((QuickPickSpec<bool>)asked).Items[0].Keys?.Invoke(MessageCatalog.EnUs);
            return (true, answer);
        };
        async Task DeleteAsync(string path)
        {
            await edited.RunAsync("assets.select", new() { ["paths"] = new JsonArray(path) });
            await edited.Commands.RunAsync("assets.delete", null, CommandSource.Key, interactive: true);
        }

        await DeleteAsync(Wood);
        Assert.Equal("Breaks references in “Room (Scene)”", warning);
        Assert.True(edited.Files.ContainsFile(Wood));
        await DeleteAsync("Assets/Set/Bare.material");
        Assert.Null(warning);

        // A folder is deleted with all it holds, the user of Wood too.
        answer = true;
        await DeleteAsync("Assets/Set");
        Assert.Null(warning);
        Assert.DoesNotContain(edited.Assets.Paths, static p => p.StartsWith("Assets/Set", StringComparison.Ordinal));
        await DeleteAsync(Wood);
        Assert.Null(warning);
        Assert.False(edited.Files.ContainsFile(Wood));
    }
}
