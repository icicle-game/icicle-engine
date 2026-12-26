using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Fields;
using Icicle.Editor.Inspector;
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
}
