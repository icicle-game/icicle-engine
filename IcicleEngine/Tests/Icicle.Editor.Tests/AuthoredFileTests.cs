using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Cutscenes;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>What holds for every kind of authored file in the Inspector.</summary>
public sealed partial class InspectorPanelTests
{
    private const string Alarm = "assets/alarm.cutscene";

    private static Dictionary<string, string> AuthoredFiles => new()
    {
        [Wood] = WoodText,
        ["assets/level.tilemap"] = TomlEmitter.Emit(new TileMap(12, 9, ["ground"]).ToJson()),
        ["assets/hill.terrain"] = TomlEmitter.Emit(new TerrainField(128).ToJson()),
        ["assets/hill.plants"] = TomlEmitter.Emit(new PlantField(64, [new() { Name = "Grass" }]).ToJson()),
        ["assets/gate.logic"] = TomlEmitter.Emit(LogicGraph.ScoringGate(2).ToJson()),
        [Guard] = TomlCodec.Emit(GuardTree.ToJson()),
        [Alarm] = "format = \"icicle.cutscene@1\"\nduration = 4.0\n",
    };

    private static Task<Rig> StartWithAuthoredFilesAsync() => Rig.StartAsync(AuthoredFiles, StateTreePlugin.Instance, CutscenePlugin.Instance);

    /// <param name="part">What of the file is replaced with something that the App does not load.</param>
    /// <param name="field">One that is shown of the file.</param>
    [Theory]
    [InlineData(Wood, "shadingModel", "0.75", "\"much\"", "metallicFactor")]
    [InlineData("assets/level.tilemap", "layer", "width = 12", "width = 0", "must be a non-negative and non-zero value")]
    [InlineData("assets/hill.terrain", "size", "size = 128", "size = 100", "The size is 100 and not a multiple of 64")]
    [InlineData("assets/hill.plants", "kinds/0", "size = 64", "size = 100", "The size is 100 and not a multiple of 64")]
    [InlineData("assets/gate.logic", "score", "score = \"", "score = \"no-", "must be Integer")]
    [InlineData(Guard, "name", "game.OtherComp", "game.Gone", "there is no Component \"game.Gone\"")]
    [InlineData(Alarm, "duration", "4.0", "-1.0", "duration must be above 0")]
    public async Task AFileThatIsChangedOutsideIsShownAsItIsNowAndSaysWhyItCannotBeLoaded(string path, string field, string part, string by, string why)
    {
        await using var rig = await StartWithAuthoredFilesAsync();
        var app = rig.App;
        bool Says() => app.Tree.PaintList.Any(n => n.Node.Text?.PlainText.Contains(why, StringComparison.Ordinal) == true);
        async Task BecomesAsync(string text, bool loads)
        {
            app.Files.SetText(path, text);
            app.Files.NotifyChanged(path);
            await app.UntilAsync(() => Says() != loads && (!loads || app.Tree.FindKey($"{path}/{field}") is not null));
        }
        rig.Asset = path;
        await app.UntilAsync(() => app.Tree.FindKey($"{path}/{field}") is not null);
        Assert.False(Says());

        var right = app.Text(path);
        Assert.Contains(part, right);
        await BecomesAsync(right.Replace(part, by, StringComparison.Ordinal), loads: false);
        await BecomesAsync(right, loads: true);
    }

    [Fact]
    public async Task OpeningAFileBringsThePanelToTheFrontThatEditsIt()
    {
        await using var rig = await StartWithAuthoredFilesAsync();
        var app = rig.App;
        var brought = new List<string>();
        var commands = new EditorCommandRegistry(() => app.Services, () => app.Undo);
        foreach (var command in new[] { "panel.focus.inspector", "timeline.open" })
            commands.Register(new EditorCommand(command, _ => command, (_, _) => { brought.Add(command); return Task.FromResult<JsonNode?>(null); }));
        new AssetsPanel(new AssetsPanelOptions(
            app.Main, app.Assets, static () => MessageCatalog.EnUs, () => app.Surface, app.Menus, static () => { }, static () => { }, app.Services.Toast, EditedInInspector: rig.Panel.Edits)).Register(commands);
        foreach (var path in AuthoredFiles.Keys)
        {
            await app.DoAsync(() => commands.RunAsync("assets.open", new JsonObject { ["path"] = path }));
            Assert.Equal((path, path == Alarm ? "timeline.open" : "panel.focus.inspector"), (path, Assert.Single(brought)));
            brought.Clear();
        }
    }
}
