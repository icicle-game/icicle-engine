using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Settings;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Tests;

/// <summary>The Plugins page of the Project Settings, on a Host whose Project has four Plugins of the engine and one of its own.</summary>
public sealed class ProjectSettingsTests : IAsyncLifetime
{
    private static readonly BuildContext Ctx = new(CorePanelTestHarness.DefaultTokens(), MessageCatalog.EnUs, static id => new UiTooltip(id));

    private readonly RealAppRig _rig = new();
    private readonly ProjectSettingsModal _modal;
    private JsonObject _content = [];
    private string? _refusal;
    private Func<MessageCatalog, string>? _locked;
    private TaskCompletionSource? _building;

    public ProjectSettingsTests()
    {
        var code = new GameCode(new GameCodeOptions(
            Main: _rig.Main, Ready: static () => true, Refused: () => _locked, CancelGestures: () => _rig.Undo.CancelAsync(),
            Status: static _ => { }, Toast: static _ => { }, Dismiss: static _ => { }));
        _modal = new ProjectSettingsModal(new ProjectSettingsOptions(
            _rig.Registry, _rig.Main, code, ProjectOpen: static () => true, Surface: static () => null, Rebuild: static () => { }));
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

    public Task InitializeAsync() => _rig.StartAsync();
    public async Task DisposeAsync() => await _rig.DisposeAsync();

    private JsonObject Plugins()
    {
        JsonObject Row(string id, string[]? needs = null, string[]? usedBy = null, JsonObject? schema = null, string group = "engine", string? summary = null, bool byGame = false, string? configuredBy = null)
        {
            string[] on = [.. _content.Select(static table => table.Key)];
            var row = new JsonObject
            {
                ["id"] = id,
                ["group"] = group,
                ["on"] = _content.ContainsKey(id),
                ["options"] = _content[id]?.DeepClone() ?? new JsonObject(),
                ["schema"] = schema?.DeepClone(),
                ["needs"] = JsonUtil.StringArray(needs ?? []),
                ["neededBy"] = JsonUtil.StringArray([.. id is "icicle.animation" or "icicle.physics.jolt" && on.Contains("icicle.footIk") ? ["icicle.footIk"] : (string[])[], .. byGame ? ["game"] : (string[])[]]),
                ["registers"] = new JsonArray(),
                ["usedBy"] = JsonUtil.StringArray(usedBy ?? []),
            };
            if (summary is not null) row["summary"] = summary;
            if (configuredBy is not null) row["configuredBy"] = configuredBy;
            return row;
        }

        var physics = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["maxBodies"] = JsonSchemaValidator.IntegerSchema(1, 100000).WithDefault(10240),
            ["workerThreads"] = new() { ["anyOf"] = new JsonArray(new JsonObject { ["const"] = "auto" }, JsonSchemaValidator.IntegerSchema()), ["default"] = 0 },
            ["interpolate"] = JsonSchemaValidator.BoolSchema().WithDefault(true),
        });
        return new JsonObject
        {
            ["content"] = _content.DeepClone(),
            ["game"] = "game",
            ["plugins"] = new JsonArray(
                Row("icicle.animation"),
                Row("icicle.audio", usedBy: ["Assets/Scenes/main.scene", "Assets/Scenes/night.scene"]),
                Row("icicle.nav", byGame: true, configuredBy: "game", schema: physics),
                Row("icicle.physics.jolt", schema: physics),
                Row("icicle.footIk", needs: ["icicle.animation", "icicle.physics.jolt"]),
                Row("acme.weather", group: "game", summary: "Rain, snow and wind.", schema: JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["drops"] = JsonSchemaValidator.IntegerSchema(1, 9000) }))),
        };
    }

    private static UiNode? Find(UiNode? root, string key) =>
        root is null ? null : root.Key == key ? root : root.Children?.Select(child => Find(child, key)).FirstOrDefault(static found => found is not null);

    private static IEnumerable<string> Texts(UiNode? node) =>
        node is null ? [] : [.. node.Text is { } text ? [text.PlainText] : (string[])[], .. (node.Children ?? []).SelectMany(Texts)];

    private static void AssertHas(string[] all, IEnumerable<string> texts) => Assert.All(all, text => Assert.Contains(text, texts));

    private UiNode Row(string plugin) => Find(_modal.Node(Ctx), plugin) ?? throw new InvalidOperationException($"No row \"{plugin}\".");
    private UiNode Switch(string plugin) => Find(Row(plugin), "switch")!;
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
    public async Task ThePageGroupsThePluginsAndSaysWhatEachDoesAndWhatHoldsIt()
    {
        await OpenAsync("icicle.audio", "icicle.nav", "icicle.animation", "icicle.physics.jolt", "icicle.footIk");

        Assert.Equal(["icicle.animation", "icicle.audio", "icicle.nav", "icicle.physics.jolt", "icicle.footIk"],
            Find(_modal.Node(Ctx), "engine")!.Children!.Skip(1).Select(static row => row.Key));
        Assert.Contains("This Game", Texts(Find(_modal.Node(Ctx), "game")));
        AssertHas(["Foot IK", "Needs Animation, Physics"], Texts(Row("icicle.footIk")));
        AssertHas(["Physics", "Needed by Foot IK"], Texts(Row("icicle.physics.jolt")));
        Assert.Contains("Needed by the Game's code", Texts(Row("icicle.nav")));
        AssertHas(["acme.weather", "Rain, snow and wind."], Texts(Row("acme.weather")));

        // The files show on demand.
        Assert.Contains("Used by 2 files", Texts(Row("icicle.audio")));
        Assert.DoesNotContain("Assets/Scenes/night.scene", Texts(Row("icicle.audio")));
        Press(Find(Row("icicle.audio"), "used-by"));
        Assert.Contains("Assets/Scenes/night.scene", Texts(Row("icicle.audio")));

        // What holds a Plugin refuses its switch.
        foreach (var (id, why) in new[]
        {
            ("icicle.physics.jolt", "Turn off what needs it first."),
            ("icicle.audio", "Remove its Components from the files that use it first."),
            ("icicle.nav", "Remove it from the requires list of the Game first."),
        })
        {
            await PressAsync(Switch(id));
            Assert.Contains(why, Texts(Row(id)));
            Assert.True(Shown(id));
        }
        Assert.DoesNotContain("Turn off what needs it first.", Texts(Row("icicle.physics.jolt")));
        Assert.Empty(_rig.Sent("host.set_plugins"));
    }

    [Fact]
    public async Task TurningOneOnShowsWhatItNeedsAndTurnsThatOnInTheSameStep()
    {
        await OpenAsync("icicle.animation");

        await PressAsync(Switch("icicle.footIk"));
        Assert.Contains("Also turns on Physics.", Texts(Row("icicle.footIk")));
        Assert.Empty(_rig.Sent("host.set_plugins"));
        // Escape takes the question back, and only then closes the window.
        _modal.Cancel();
        Assert.True(_modal.IsOpen);
        Assert.Null(Find(Row("icicle.footIk"), "turn-on"));

        await PressAsync(Switch("icicle.footIk"));
        await PressAsync(Find(Row("icicle.footIk"), "turn-on"));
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
        await OpenAsync("icicle.physics.jolt", "acme.weather");
        UiTextInput Box(string plugin, string option) => Find(Find(Row(plugin), option), "input")!.TextInput!;
        async Task TypeAsync(string plugin, string option, string text)
        {
            _rig.Run(() => Box(plugin, option).OnCommit!(text));
            await _rig.SettleAsync();
        }

        Assert.Null(Find(Row("icicle.footIk"), "options"));
        Assert.Contains("Max Bodies", Texts(Row("icicle.physics.jolt")));

        await PressAsync(Find(Find(Row("icicle.physics.jolt"), "interpolate"), "check"));
        Assert.Equal("""{"icicle.physics.jolt":{"interpolate":false},"acme.weather":{}}""", Content);
        await PressAsync(Find(Find(Row("icicle.physics.jolt"), "interpolate"), "check"));
        Assert.Equal("""{"icicle.physics.jolt":{},"acme.weather":{}}""", Content);

        // What the Game's code sets is not for the file to set.
        await PressAsync(Switch("icicle.nav"));
        Assert.Contains("Options set by the Game's code", Texts(Row("icicle.nav")));
        Assert.Null(Find(Row("icicle.nav"), "options"));
        _content.Remove("icicle.nav");
        await OpenAsync();

        // One that takes a word or a number.
        Assert.Equal("0", Box("icicle.physics.jolt", "workerThreads").Value);
        await TypeAsync("icicle.physics.jolt", "workerThreads", "auto");
        Assert.Equal("""{"workerThreads":"auto"}""", _content["icicle.physics.jolt"]!.ToJsonString());
        await TypeAsync("icicle.physics.jolt", "workerThreads", "4");
        Assert.Equal("""{"workerThreads":4}""", _content["icicle.physics.jolt"]!.ToJsonString());
        await TypeAsync("icicle.physics.jolt", "workerThreads", "0");
        Assert.Equal("{}", _content["icicle.physics.jolt"]!.ToJsonString());

        // One without a usual value is not set until it is given, and again when it is emptied.
        Assert.Equal(("", "Not set"), (Box("acme.weather", "drops").Value, Box("acme.weather", "drops").Placeholder));
        await TypeAsync("acme.weather", "drops", "800");
        Assert.Equal("""{"drops":800}""", _content["acme.weather"]!.ToJsonString());
        await TypeAsync("acme.weather", "drops", "");
        Assert.Equal("{}", _content["acme.weather"]!.ToJsonString());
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
        Assert.Contains("Rebuilding the Game…", Texts(_modal.Node(Ctx)));
        await PressAsync(Switch("icicle.nav"));
        await PressAsync(Switch("icicle.animation"));
        Assert.True(Shown("icicle.audio") && Shown("icicle.nav") && Shown("icicle.animation"));
        Assert.Single(_rig.Sent("host.set_plugins"));

        _building.SetResult();
        await _rig.UntilAsync(() => _content.Count == 3);
        await _rig.SettleAsync();
        Assert.Equal(2, _rig.Sent("host.set_plugins").Count);
        Assert.DoesNotContain("Rebuilding the Game…", Texts(_modal.Node(Ctx)));
    }

    [Fact]
    public async Task AProjectWhosePluginsCannotBeReadSaysWhy()
    {
        _rig.Faked["host.plugins"] = static _ => throw new IcicleError(IcicleErrorCodes.BadState, "The App was served from a Game, not a Project.");
        await OpenAsync();
        Assert.Contains("The App was served from a Game, not a Project.", Texts(_modal.Node(Ctx)));
    }
}
