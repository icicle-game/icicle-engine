using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Settings;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Tests;

/// <summary>The Project Settings on a Host with three Plugins that are always on, whose Project can turn on five of the engine and one of its own.</summary>
public sealed class ProjectSettingsTests : IAsyncLifetime
{
    private static readonly BuildContext Ctx = new(CorePanelTestHarness.DefaultTokens(), MessageCatalog.EnUs, static id => new UiTooltip(id));

    // Too low for the whole list.
    private readonly RealAppRig _rig = new() { Window = (960, 400) };
    private readonly ProjectSettingsModal _modal;
    private JsonObject _content = [];
    private string? _refusal;
    private Func<MessageCatalog, string>? _locked;
    private TaskCompletionSource? _building;
    private int _version;

    public ProjectSettingsTests()
    {
        var code = new GameCode(new GameCodeOptions(
            Main: _rig.Main, Ready: static () => true, Refused: () => _locked, CancelGestures: () => _rig.Undo.CancelAsync(),
            Status: static _ => { }, Toast: static _ => { }, Dismiss: static _ => { }));
        _modal = new ProjectSettingsModal(new ProjectSettingsOptions(
            _rig.Registry, _rig.Main, code, ProjectOpen: static () => true, Surface: () => _rig.Surface, Rebuild: Rebuild, Play: () => _rig.Play));
        _modal.Register(_rig.Registry);
        _rig.Faked["host.plugins"] = _ => Plugins();
        _rig.Faked["host.set_plugins"] = given =>
        {
            if (_refusal is not null) throw new IcicleError(IcicleErrorCodes.BadState, _refusal);
            var previous = _content;
            _content = (JsonObject)given["plugins"]!.DeepClone();
            return new JsonObject { ["previous"] = previous.DeepClone() };
        };
    }

    private void Rebuild()
    {
        _version++;
        _rig.Surface?.Tree.Invalidate();
    }

    public Task InitializeAsync() => _rig.StartAsync();
    public async Task DisposeAsync() => await _rig.DisposeAsync();

    private JsonObject Plugins()
    {
        JsonObject Row(string id, string[]? needs = null, string[]? usedBy = null, JsonObject? schema = null, string group = "engine", string? summary = null, bool byGame = false, string? configuredBy = null)
        {
            var row = new JsonObject
            {
                ["id"] = id,
                ["group"] = group,
                ["on"] = group == "always" || _content.ContainsKey(id),
                ["options"] = _content[id]?.DeepClone() ?? new JsonObject(),
                ["schema"] = schema?.DeepClone(),
            };
            if (summary is not null) row["summary"] = summary;
            if (configuredBy is not null) row["configuredBy"] = configuredBy;
            if (group == "always") return row;
            row["needs"] = JsonUtil.StringArray(needs ?? []);
            row["neededBy"] = JsonUtil.StringArray([.. id is "icicle.animation" or "icicle.physics.jolt" && _content.ContainsKey("icicle.footIk") ? ["icicle.footIk"] : (string[])[], .. byGame ? ["game"] : (string[])[]]);
            row["registers"] = new JsonArray();
            row["usedBy"] = JsonUtil.StringArray(usedBy ?? []);
            return row;
        }

        static JsonObject Options(params (string Name, JsonObject Schema)[] options) =>
            JsonSchemaValidator.ObjectSchema(options.ToDictionary(static o => o.Name, static o => o.Schema));

        var physics = Options(
            ("maxBodies", JsonSchemaValidator.IntegerSchema(1, 100000).WithDefault(10240).WithDescription("How many bodies there can be at once. Bodies beyond it are not simulated.")),
            ("workerThreads", new() { ["anyOf"] = new JsonArray(new JsonObject { ["const"] = "auto" }, JsonSchemaValidator.IntegerSchema()), ["default"] = 0 }),
            ("interpolate", JsonSchemaValidator.BoolSchema().WithDefault(true)),
            ("broadPhase", FieldSchema.EnumOf("sweepAndPrune", "linear").Default("linear").JsonSchema),
            ("draws", FieldSchema.FlagsOf(("bodies", 1u), ("joints", 2u)).Default(1u).JsonSchema));
        return new JsonObject
        {
            ["content"] = _content.DeepClone(),
            ["game"] = "game",
            ["plugins"] = new JsonArray(
            [
                Row("icicle.app", group: "always", schema: Options(("seed", JsonSchemaValidator.IntegerSchema(0).WithDefault(0)))),
                Row("icicle.render", group: "always", schema: Options(
                    ("upscaler", JsonSchemaValidator.EnumSchema("none", "auto", "tsr").WithDefault("none")),
                    ("quality", JsonSchemaValidator.EnumSchema([.. UpscaleMath.QualityNames]).WithDefault("quality")),
                    ("sharpness", JsonSchemaValidator.NumberSchema().WithDefault(0)),
                    ("width", JsonSchemaValidator.IntegerSchema(1).WithDefault(1280)))),
                Row("icicle.assetResidency", group: "always", schema: Options(("budgets", Options(("geometry", JsonSchemaValidator.IntegerSchema()))))),
                Row("icicle.animation"),
                Row("icicle.audio", usedBy: [.. Enumerable.Range(1, 7).Select(static i => $"Assets/Scenes/level{i}.scene")]),
                Row("icicle.nav", byGame: true, configuredBy: "game", schema: physics),
                Row("icicle.physics.jolt", schema: physics),
                Row("icicle.footIk", needs: ["icicle.animation", "icicle.physics.jolt"]),
                Row("acme.weather", group: "game", summary: "Rain, snow and wind.", schema: Options(
                    ("drops", JsonSchemaValidator.IntegerSchema(1, 9000)),
                    ("slant", FieldSchema.F32.Default(0.7853982f).Unit("rad").JsonSchema),
                    ("wind", FieldSchema.Vec3f.JsonSchema),
                    ("sky", FieldSchema.Vec3f.Color().JsonSchema))),
                .. _content.ContainsKey("icicle.net") ? [Row("icicle.net", schema: Options(("mostDelay", JsonSchemaValidator.IntegerSchema(1, 30).WithDefault(20))))] : (JsonNode[])[],
            ]),
        };
    }

    /// <summary>The window where the rig draws its Panels.</summary>
    private sealed class Drawn(ProjectSettingsTests test) : IEditorPanel
    {
        public int Version => test._version;
        public UiNode Build(BuildContext ctx) => new() { Children = test._modal.Node(ctx) is { } window ? [window] : [] };
        public void Frame(PanelFrame frame) => test._modal.Frame();
    }

    private static UiNode? Find(UiNode? root, string key) =>
        root is null ? null : root.Key == key ? root : root.Children?.Select(child => Find(child, key)).FirstOrDefault(static found => found is not null);

    private static IEnumerable<string> Texts(UiNode? node) =>
        node is null ? [] : [.. node.Text is { } text ? [text.PlainText] : (string[])[], .. (node.Children ?? []).SelectMany(Texts)];

    private UiNode Window => _modal.Node(Ctx) ?? throw new InvalidOperationException("The window is closed.");
    private UiNode Tabs => Find(Window, "pages")!;
    private UiNode Page => Find(Window, "body")!.Children![1];
    private UiNode Row(string plugin) => Find(Page, plugin) ?? throw new InvalidOperationException($"No row \"{plugin}\".");
    private UiNode Switch(string plugin) => Find(Row(plugin), "switch")!;
    private UiNode? Note(string plugin) => Find(Row(plugin), $"note-{plugin}");
    private bool Shown(string plugin) => Switch(plugin).States!.Checked == UiCheckedState.Checked;

    private static void Press(UiNode? node) =>
        node!.OnClick!(new UiPointerEvent("n", "n", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));

    private Task PressAsync(UiNode? node)
    {
        _rig.Run(() => Press(node));
        return _rig.SettleAsync();
    }

    private async Task OpenAsync(params string[] on)
    {
        foreach (var id in on) _content[id] = new JsonObject();
        await _rig.RunAsync("project.settings");
        await _rig.SettleAsync();
        Assert.True(_modal.IsOpen);
    }

    private string Content => _content.ToJsonString();

    [Fact]
    public async Task TheListHasARowOfOneHeightForEachPluginWithItsNameWhatItDoesAndASwitch()
    {
        await OpenAsync("icicle.audio", "icicle.nav", "icicle.animation", "icicle.physics.jolt", "icicle.footIk");

        string[] Rows(string group) => [.. Find(Find(Page, group), "card")!.Children!.Select(static row => row.Key!)];
        Assert.Equal(["icicle.animation", "icicle.audio", "icicle.nav", "icicle.physics.jolt", "icicle.footIk"], Rows("engine"));
        Assert.Equal(["acme.weather"], Rows("game"));
        Assert.Contains("This Game", Texts(Find(Page, "game")));
        Assert.Equal(["Foot IK", "Plants a walking character's feet on slopes and steps."], Texts(Row("icicle.footIk")));
        Assert.Equal(["acme.weather", "Rain, snow and wind."], Texts(Row("acme.weather")));
        Assert.Single(Rows("engine").Concat(Rows("game")).Select(id => Switch(id).Style!.Height).Distinct());

        // What it needs is in the tooltip, with its id.
        var tooltip = Switch("icicle.footIk").Tooltip!;
        Assert.Equal(("Foot IK", "Needs Animation, Physics"), (tooltip.Title, tooltip.Description));
        Assert.Equal(["icicle.footIk"], tooltip.Data!);
        Assert.Null(Switch("icicle.animation").Tooltip!.Description);
    }

    [Fact]
    public async Task ASwitchThatCannotTurnOffSaysWhatHoldsThePlugin()
    {
        await OpenAsync("icicle.audio", "icicle.nav", "icicle.animation", "icicle.physics.jolt", "icicle.footIk");

        foreach (var (id, why) in new (string, string[])[]
        {
            ("icicle.physics.jolt", ["Turn off what needs it first: Foot IK."]),
            ("icicle.nav", ["The Game's code requires it. Remove it from the requires list first."]),
            ("icicle.audio",
            [
                "Remove its Components from these files first:", "Assets/Scenes/level1.scene", "Assets/Scenes/level2.scene", "Assets/Scenes/level3.scene",
                "Assets/Scenes/level4.scene", "Assets/Scenes/level5.scene", "and 2 more",
            ]),
        })
        {
            await PressAsync(Switch(id));
            Assert.Equal(why, Texts(Note(id)));
            Assert.True(Shown(id));
        }
        // Only one is open. It closes with another press of its switch, beside the rows, and with Escape, which leaves the window open.
        Assert.Null(Note("icicle.physics.jolt"));
        await PressAsync(Switch("icicle.audio"));
        Assert.Null(Note("icicle.audio"));
        await PressAsync(Switch("icicle.audio"));
        await PressAsync(Find(Page, "list"));
        Assert.Null(Note("icicle.audio"));
        await PressAsync(Switch("icicle.audio"));
        _modal.Cancel();
        Assert.Null(Note("icicle.audio"));
        Assert.Empty(_rig.Sent("host.set_plugins"));
    }

    [Fact]
    public async Task TurningOneOnShowsWhatItNeedsAndTurnsThatOnInTheSameStep()
    {
        await OpenAsync("icicle.animation");

        await PressAsync(Switch("icicle.footIk"));
        Assert.Equal(["Also turns on Physics.", "Turn On", "Cancel"], Texts(Note("icicle.footIk")));
        await PressAsync(Find(Note("icicle.footIk"), "cancel"));
        Assert.Null(Note("icicle.footIk"));
        Assert.False(Shown("icicle.footIk"));
        Assert.Empty(_rig.Sent("host.set_plugins"));

        await PressAsync(Switch("icicle.footIk"));
        await PressAsync(Find(Note("icicle.footIk"), "turn-on"));
        Assert.Equal("""{"icicle.animation":{},"icicle.physics.jolt":{},"icicle.footIk":{}}""", Content);
        Assert.Single(_rig.Sent("host.set_plugins"));
        Assert.True(Shown("icicle.footIk") && Shown("icicle.physics.jolt"));

        // With nothing missing it asks nothing.
        await PressAsync(Switch("icicle.footIk"));
        Assert.Equal("""{"icicle.animation":{},"icicle.physics.jolt":{}}""", Content);
        await PressAsync(Switch("icicle.footIk"));
        Assert.True(Shown("icicle.footIk"));

        _modal.Cancel();
        Assert.False(_modal.IsOpen);
    }

    [Fact]
    public async Task ANoteThatOpensBelowTheEdgeOfTheWindowIsScrolledTo()
    {
        await OpenAsync("icicle.animation");
        _rig.Show(("settings", new Drawn(this)));
        await _rig.SettleAsync();
        await PressAsync(Switch("icicle.footIk"));

        var note = _rig.Tree.FindKey("note-icicle.footIk")!;
        var page = note.Parent!;
        while (page.Node.Style?.Overflow != OverflowMode.Scroll) page = page.Parent!;
        Assert.InRange(note.Y + note.Height, page.Y, page.Y + page.Height);
    }

    [Fact]
    public async Task APluginWithOptionsHasAPageOfItsOwnWhileItIsOn()
    {
        await OpenAsync();
        string[] TabTexts() => [.. Texts(Tabs)];
        // The options of the third that is always on are no fields.
        Assert.Equal(["Plugins", "Game", "Application", "Rendering"], TabTexts());

        await PressAsync(Switch("icicle.animation"));
        Assert.Equal(["Plugins", "Game", "Application", "Rendering"], TabTexts());
        await PressAsync(Switch("icicle.physics.jolt"));
        await PressAsync(Switch("acme.weather"));
        Assert.Equal(["Plugins", "Game", "Application", "Rendering", "Plugin Settings", "Physics", "acme.weather"], TabTexts());

        await PressAsync(Find(Tabs, "icicle.physics.jolt"));
        Assert.Equal(["Physics", "Moves rigid bodies, characters and joints, and answers ray casts.", "Max Bodies"], Texts(Page).Take(3));
        Assert.Null(Find(Page, "list"));

        // When it goes, so does its page, and the list is there again.
        await _rig.DoAsync(() => _rig.Undo.UndoAsync());
        await _rig.DoAsync(() => _rig.Undo.UndoAsync());
        await _rig.SettleAsync();
        Assert.Equal(["Plugins", "Game", "Application", "Rendering"], TabTexts());
        Assert.NotNull(Find(Page, "list"));
        await _rig.DoAsync(() => _rig.Undo.RedoAsync());
        await _rig.SettleAsync();
        Assert.NotNull(Find(Page, "list"));
    }

    [Fact]
    public async Task TheWindowOpensOnlyOnceItHasThePageThatWasAskedFor()
    {
        var answered = new TaskCompletionSource();
        _rig.Hold = ("host.plugins", answered.Task);
        Task opening = null!;
        _rig.Run(() => opening = _rig.Registry.RunAsync("project.settings", new JsonObject { ["page"] = "icicle.render" }, CommandSource.Protocol));
        await _rig.SettleAsync();
        Assert.False(_modal.IsOpen);
        answered.SetResult();
        await _rig.UntilAsync(() => opening.IsCompleted);
        Assert.Equal("icicle.render", Assert.Single(Tabs.Children!, static tab => tab.States?.Selected == true).Key);
    }

    [Fact]
    public async Task HowThePictureIsScaledUpIsChosenOnThePageOfTheRenderer()
    {
        await _rig.RunAsync("project.settings", new JsonObject { ["page"] = "icicle.render" });
        await _rig.SettleAsync();
        string[] rows = ["Upscaling", "Upscaler", "Off", "Quality", "Quality", "Sharpness", "Without a Window"];
        Assert.Equal(rows, Texts(Page).Where(text => rows.Contains(text)));
        // Neither counts while nothing is scaled up.
        bool Locked(string option) => Find(Find(Page, $"icicle.render.{option}"), "control")!.Children![0].States?.Disabled == true;
        Assert.Equal((false, true, true), (Locked("upscaler"), Locked("quality"), Locked("sharpness")));

        await PressAsync(Find(Find(Page, "icicle.render.upscaler"), "select"));
        await PressAsync(Find(Page, "tsr"));
        Assert.Equal("""{"icicle.render":{"upscaler":"tsr"}}""", Content);
        Assert.Equal((false, false, false), (Locked("upscaler"), Locked("quality"), Locked("sharpness")));
    }

    [Fact]
    public async Task AChangeIsUndoneAndRedoneUnlessTheFileChangedSince()
    {
        _content["icicle.physics.jolt"] = new JsonObject { ["maxBodies"] = 500 };
        _content["icicle.app"] = new JsonObject { ["seed"] = 7 };
        await OpenAsync();
        await PressAsync(Switch("icicle.physics.jolt"));
        // What the page does not show stays.
        Assert.Equal("""{"icicle.app":{"seed":7}}""", Content);
        Assert.Equal("Change Plugins", _rig.Undo.UndoLabel!(MessageCatalog.EnUs));

        // As from a Host, the answer comes later, when the undo has long begun.
        _rig.Hold = ("host.plugins", Task.Delay(50));
        await _rig.DoAsync(() => _rig.Undo.UndoAsync());
        Assert.Equal("""{"icicle.physics.jolt":{"maxBodies":500},"icicle.app":{"seed":7}}""", Content);
        await _rig.SettleAsync();
        Assert.True(Shown("icicle.physics.jolt"));
        await _rig.DoAsync(() => _rig.Undo.RedoAsync());
        Assert.Equal("""{"icicle.app":{"seed":7}}""", Content);

        _content["icicle.audio"] = new JsonObject();
        var changed = await Assert.ThrowsAsync<IcicleError>(() => _rig.DoAsync(() => _rig.Undo.UndoAsync()));
        Assert.Equal(IcicleErrorCodes.Conflict, changed.Code);
        Assert.True(_content.ContainsKey("icicle.audio"));
        await _rig.DoAsync(() => _rig.Undo.UndoAsync(force: true));
        Assert.False(_content.ContainsKey("icicle.audio"));
    }

    [Fact]
    public async Task AnOptionIsInTheFileOnlyWhileItIsNotTheUsualOne()
    {
        await OpenAsync("icicle.physics.jolt", "icicle.nav", "acme.weather");
        UiNode Field(string plugin, string option)
        {
            if (Page.Key != plugin) Press(Find(Tabs, plugin));
            return Find(Page, $"{plugin}.{option}")!;
        }
        UiTextInput Box(string plugin, string option) => Find(Field(plugin, option), "input")!.TextInput!;
        async Task<string> TypeAsync(string plugin, string option, string text)
        {
            var box = Box(plugin, option);
            _rig.Run(() => box.OnCommit!(text));
            await _rig.SettleAsync();
            return _content[plugin]?.ToJsonString() ?? "no table";
        }

        await PressAsync(Find(Field("icicle.physics.jolt", "interpolate"), "switch"));
        Assert.Equal("""{"icicle.physics.jolt":{"interpolate":false},"icicle.nav":{},"acme.weather":{}}""", Content);
        await PressAsync(Find(Field("icicle.physics.jolt", "interpolate"), "reset"));
        Assert.Equal("""{"icicle.physics.jolt":{},"icicle.nav":{},"acme.weather":{}}""", Content);

        // One that takes a word or a number.
        Assert.Equal("0", Box("icicle.physics.jolt", "workerThreads").Value);
        Assert.Equal("""{"workerThreads":"auto"}""", await TypeAsync("icicle.physics.jolt", "workerThreads", "auto"));
        Assert.Equal("""{"workerThreads":4}""", await TypeAsync("icicle.physics.jolt", "workerThreads", "4"));
        Assert.Equal("{}", await TypeAsync("icicle.physics.jolt", "workerThreads", "0"));

        // One without a usual value is not set until it is given, and again when it is emptied.
        Assert.Equal(("", "Not set"), (Box("acme.weather", "drops").Value, Box("acme.weather", "drops").Placeholder));
        Assert.Equal("""{"drops":800}""", await TypeAsync("acme.weather", "drops", "800"));
        Assert.Equal("{}", await TypeAsync("acme.weather", "drops", ""));

        // What has no field of its own here is typed as the Inspector copies it. What is not that goes to the Game as it is, which says what it takes.
        Assert.Equal("""{"wind":[1,0,-2.5]}""", await TypeAsync("acme.weather", "wind", "1, 0, -2.5"));
        Assert.Equal("1, 0, -2.5", Box("acme.weather", "wind").Value);
        Assert.Equal("""{"wind":"west"}""", await TypeAsync("acme.weather", "wind", "west"));
        Assert.Equal("west", Box("acme.weather", "wind").Value);
        Assert.Equal("{}", await TypeAsync("acme.weather", "wind", ""));
        Assert.Equal("""{"sky":[1,0,0]}""", await TypeAsync("acme.weather", "sky", "1, 0, 0"));
        Assert.Equal("1, 0, 0, 1", Box("acme.weather", "sky").Value);
        Assert.Equal("""{"sky":"1 0 0"}""", await TypeAsync("acme.weather", "sky", "1 0 0"));
        Assert.Equal("1 0 0", Box("acme.weather", "sky").Value);
        Assert.Equal("{}", await TypeAsync("acme.weather", "sky", ""));
        Assert.Contains("45.0°", Texts(Field("acme.weather", "slant")));

        // A choice is shown by its name and written as its word.
        await PressAsync(Find(Field("icicle.physics.jolt", "broadPhase"), "select"));
        Assert.Equal(["Linear", "Sweep And Prune", "Linear"], Texts(Field("icicle.physics.jolt", "broadPhase")).Skip(1));
        await PressAsync(Find(Field("icicle.physics.jolt", "broadPhase"), "sweepAndPrune"));
        Assert.Equal("""{"broadPhase":"sweepAndPrune"}""", _content["icicle.physics.jolt"]!.ToJsonString());
        await PressAsync(Find(Field("icicle.physics.jolt", "broadPhase"), "reset"));
        Assert.Equal("{}", _content["icicle.physics.jolt"]!.ToJsonString());

        // One of flags is the sum of those that are on.
        await PressAsync(Find(Field("icicle.physics.jolt", "draws"), "select"));
        Assert.Equal(["Bodies", "Bodies", "Joints"], Texts(Field("icicle.physics.jolt", "draws")).Skip(1));
        await PressAsync(Find(Field("icicle.physics.jolt", "draws"), "2"));
        Assert.Equal("""{"draws":3}""", _content["icicle.physics.jolt"]!.ToJsonString());
        await PressAsync(Find(Field("icicle.physics.jolt", "draws"), "2"));
        Assert.Equal("{}", _content["icicle.physics.jolt"]!.ToJsonString());

        // A Plugin that is always on has a table only while that gives it an option.
        async Task StepAsync(string key)
        {
            var seed = Find(Find(Field("icicle.app", "seed"), "control"), "icicle.app.seed")!;
            _rig.Run(() => seed.OnKeyDown!(new UiKeyEvent("seed", key, key, InputModifier.None, false, key["Arrow".Length..], () => { })));
            await _rig.SettleAsync();
        }
        await StepAsync("ArrowUp");
        Assert.Equal("""{"seed":1}""", _content["icicle.app"]!.ToJsonString());
        await StepAsync("ArrowDown");
        Assert.False(_content.ContainsKey("icicle.app"));

        // What the Game's code sets is not for the file to set.
        Press(Find(Tabs, "icicle.nav"));
        Assert.Equal(["Navigation", "Finds ways around obstacles and walks Nav Agents along them.", "Set by the Game's code. Remove them there to set them here."], Texts(Page));
    }

    /// <summary>It belongs to the one who sits at this Editor, and not to the Project.</summary>
    [Fact]
    public async Task TheNetworkBetweenThePlayersInTheEditorIsSetWithoutAChangeOfTheFile()
    {
        await OpenAsync("icicle.net");
        await PressAsync(Find(Tabs, "icicle.net"));
        foreach (var key in new[] { "delay", "delay", "delay", "jitter", "jitter", "loss" })
        {
            var field = Find(Find(Find(Page, $"network-{key}"), "control"), $"network-{key}")!;
            _rig.Run(() => field.OnKeyDown!(new UiKeyEvent(key, "ArrowUp", "ArrowUp", InputModifier.None, false, "Up", () => { })));
            await _rig.SettleAsync();
        }
        Assert.Equal(new PlayNetwork(3, 2, 1), _rig.Play.Network);
        Assert.Equal("""{"icicle.net":{}}""", Content);
    }

    [Fact]
    public async Task AnOptionSaysWhatItIsForUnderItsNameAndHasItsFieldAtTheRightEdge()
    {
        await OpenAsync("icicle.physics.jolt", "acme.weather");
        await PressAsync(Find(Tabs, "icicle.physics.jolt"));
        // One sentence has room in the row, and its tooltip has all of it.
        var label = Find(Find(Page, "icicle.physics.jolt.maxBodies"), "label")!;
        Assert.Equal(["Max Bodies", "How many bodies there can be at once."], Texts(label));
        Assert.Equal("How many bodies there can be at once. Bodies beyond it are not simulated.", label.Tooltip!.Description);

        _rig.Show(("settings", new Drawn(this)));
        await _rig.SettleAsync();
        LaidOutUiNode At(string key) => _rig.Tree.FindKey(key) ?? throw new InvalidOperationException($"Nothing \"{key}\" is drawn.");
        var card = At("options");
        var rows = new[] { "maxBodies", "workerThreads", "interpolate" }.Select(option => At($"icicle.physics.jolt.{option}")).ToArray();
        var fields = rows.Select(row => _rig.Tree.PaintList.Single(part => part.Node.Key == "control" && part.Parent?.Id == row.Id)).ToArray();
        Assert.Single(rows.Select(static row => row.Height).Distinct());
        Assert.All(fields, field => Assert.Equal(card.X + card.Width - 17.0, field.X + field.Width, 1.0));
        // A number does not stretch over the page.
        Assert.InRange(fields[0].Width, 80.0, 160.0);
    }

    [Fact]
    public async Task ARefusedChangeSaysWhyAndLeavesThePageAsTheFileIs()
    {
        await OpenAsync();
        _refusal = "\"icicle.audio\" does not start.";
        await PressAsync(Switch("icicle.audio"));
        Assert.Equal(_refusal, Assert.Single(_rig.Toasts).Detail);
        Assert.False(Shown("icicle.audio"));
        Assert.False(_rig.Undo.CanUndo);

        // While the Game plays nothing changes.
        _locked = static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying);
        Assert.Null(Switch("icicle.audio").OnClick);
        Assert.Equal("Available while not playing", Switch("icicle.audio").Tooltip!.Reason);
    }

    [Fact]
    public async Task ChangesMadeDuringARebuildFollowItTogether()
    {
        await OpenAsync();
        _building = new TaskCompletionSource();
        _rig.Hold = ("host.set_plugins", _building.Task);
        await PressAsync(Switch("icicle.audio"));
        Assert.True(Shown("icicle.audio"));
        // It is told where nothing moves for it.
        Assert.Contains("Rebuilding the Game…", Texts(Find(Window, "header")));
        Assert.DoesNotContain("Rebuilding the Game…", Texts(Page));
        await PressAsync(Switch("icicle.nav"));
        await PressAsync(Switch("icicle.animation"));
        Assert.True(Shown("icicle.audio") && Shown("icicle.nav") && Shown("icicle.animation"));
        Assert.Single(_rig.Sent("host.set_plugins"));

        _building.SetResult();
        await _rig.UntilAsync(() => _content.Count == 3);
        await _rig.SettleAsync();
        Assert.Equal(2, _rig.Sent("host.set_plugins").Count);
        Assert.DoesNotContain("Rebuilding the Game…", Texts(Window));
    }

    [Fact]
    public async Task AProjectWhosePluginsCannotBeReadSaysWhy()
    {
        _rig.Faked["host.plugins"] = static _ => throw new IcicleError(IcicleErrorCodes.BadState, "The App was served from a Game, not a Project.");
        await OpenAsync();
        Assert.Contains("The App was served from a Game, not a Project.", Texts(Window));
    }
}
