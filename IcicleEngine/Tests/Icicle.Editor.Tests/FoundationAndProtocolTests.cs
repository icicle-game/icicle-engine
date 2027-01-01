using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Themes;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class FoundationAndProtocolTests
{
    [Theory]
    [InlineData("scenes/main.scene", "main.scene")]
    [InlineData("C:\\proj\\assets\\hero.gltf", "hero.gltf")]
    [InlineData("assets/models/", "models")]
    [InlineData("solo", "solo")]
    public void BaseNameHandlesSlashBackslashAndTrailingSeparators(string input, string expected)
    {
        Assert.Equal(expected, Paths.BaseName(input));
    }

    [Fact]
    public void FolderFileAndRefPathFollowAssetPathContract()
    {
        Assert.Equal("assets/models", Paths.FolderOf("assets/models/hero.gltf"));
        Assert.Equal("", Paths.FolderOf("main.scene"));
        Assert.Equal("models/hero.gltf", Paths.FileOf("models/hero.gltf#body"));
        Assert.Equal("models/hero.gltf", Paths.FileOf("models/hero.gltf"));
        Assert.Equal("materials/steel.mat", Paths.RefPath("icicle.material:materials/steel.mat"));
        Assert.Equal("plain/path", Paths.RefPath("plain/path"));
        Assert.Equal("assets/sub/hero.gltf", Paths.Join("assets/", "/sub\\hero.gltf"));
        Assert.Equal("assets/hero.gltf", Paths.Normalize("assets\\sub\\..\\hero.gltf"));
    }

    [Fact]
    public void AnEntityHasTheIconOfTheComponentThatSaysMostAboutIt()
    {
        var icons = new ComponentIcons(JsonNode.Parse("""
            {
              "game.Lamp": { "x-icicle": { "icon": "light-spot", "iconRank": 70 } },
              "game.Bulb": { "x-icicle": { "icon": "light-point", "iconRank": 70 } },
              "game.Shape": { "x-icicle": { "icon": "mesh", "iconRank": 10 } },
              "game.Place": { "x-icicle": { "icon": "transform", "iconRank": 0 } },
              "game.Misspelt": { "x-icicle": { "icon": "no-such-icon", "iconRank": 90 } },
              "game.Health": { "x-icicle": {} }
            }
            """) as JsonObject);
        Assert.Equal(IconName.LightSpot, icons.OfEntity(["game.Misspelt", "game.Shape", "game.Lamp", "game.Place"]));
        Assert.Equal(IconName.LightPoint, icons.OfEntity(["game.Lamp", "game.Bulb"]));
        Assert.Equal(IconName.Entity, icons.OfEntity(["game.Place", "game.Health"]));
        Assert.Equal(IconName.Transform, icons.Of("game.Place"));
        Assert.Equal([IconName.Component, IconName.Component, IconName.Component], new[] { "game.Misspelt", "game.Health", "game.Unknown" }.Select(icons.Of));
    }

    [Fact]
    public void ThemesProjectAvailableInfoAndDiagnosticsWithoutReflection()
    {
        var catalog = UserThemeCodec.ResolveThemeCatalog(
        [
            new UserThemeFile("broken-one", "accent = \"not-a-color\"\n", "/tmp/broken-one.toml"),
        ]);

        var glacier = catalog.First(e => e.Id == "glacier");
        var avail = EditorThemes.AvailableTheme(glacier);
        Assert.Equal("glacier", avail.Id);
        Assert.Equal("dark", avail.Mode);
        Assert.Equal("builtin", avail.Source);
        Assert.Equal("ok", avail.Status);

        var info = EditorThemes.ThemeInfo(glacier);
        Assert.NotNull(info.Seeds);
        Assert.NotNull(info.Tokens);
        var tokens = Enum.GetValues<ColorTokenName>().Select(static t => t.ToDotPath()).ToArray();
        Assert.Equal(tokens, info.Tokens.Keys);
        Assert.All(info.Tokens.Values, v => Assert.Matches("^#[0-9a-f]{8}$", v));
        Assert.NotNull(info.Contrast);
        Assert.Equal(
            ColorTokenDerivation.Derive(glacier.Definition!.Seeds).Contrast.Select(static c => (c.Fg.ToDotPath(), c.Bg.ToDotPath())),
            info.Contrast.Value.Select(static c => (c.Fg, c.Bg)));

        var json = info.ToJson();
        Assert.Equal("glacier", json["id"]!.GetValue<string>());
        Assert.Equal(tokens, ((JsonObject)json["tokens"]!).Select(static t => t.Key));

        var broken = catalog.First(e => e.Id == "broken-one");
        var brokenAvail = EditorThemes.AvailableTheme(broken);
        Assert.Null(brokenAvail.Mode);
        Assert.Equal("broken", brokenAvail.Status);
        var brokenInfo = EditorThemes.ThemeInfo(broken);
        Assert.Null(brokenInfo.Seeds);
        Assert.Null(brokenInfo.Tokens);

        var missingToast = EditorThemes.ThemeToast("ghost", null, kept: false);
        Assert.Equal(ToastKind.Error, missingToast.Kind);
        Assert.Contains("ghost", missingToast.Text(MessageCatalog.EnUs), StringComparison.Ordinal);

        var keptToast = EditorThemes.ThemeToast("broken-one", broken, kept: true);
        Assert.Equal(ToastKind.Error, keptToast.Kind);
        Assert.NotNull(keptToast.LocalizedDetail);
    }

    [Fact]
    public void ProtocolTypesSerializeAndDefaultInputWindowToMain()
    {
        var cmdInfo = new EditorCommandInfo(
            Id: "scene.save",
            Title: "Save Scene",
            Category: "file",
            Keys: ["Ctrl+S"],
            Enabled: true,
            Description: "Save the open Scene.",
            When: "sceneOpen",
            Checked: false);
        var cmdJson = cmdInfo.ToJson();
        Assert.Equal("scene.save", cmdJson["id"]!.GetValue<string>());
        Assert.Equal("Ctrl+S", cmdJson["keys"]![0]!.GetValue<string>());
        Assert.False(cmdJson["checked"]!.GetValue<bool>());

        var uiNode = new EditorUiNode(
            Id: "shell/header",
            Role: "toolbar",
            Rect: new LayoutRect(0, 0, 1280, 48),
            States: ["focused"],
            Layer: "base",
            Name: "Header");
        var uiTree = new EditorUiTree(Scale: 2.0, Nodes: [uiNode]);
        var treeJson = uiTree.ToJson();
        Assert.Equal(2.0, treeJson["scale"]!.GetValue<double>());
        Assert.Equal("shell/header", treeJson["nodes"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task CommandArgsShortcutsAndUndoCommandsIntegrateWithRegistry()
    {
        var mismatch = CommandArgs.CheckedId(id => id == "ok" ? null : "bad id")(JsonValue.Create("nope"), "args.id");
        Assert.NotNull(mismatch);
        Assert.Equal("args.id", mismatch!.Path);
        Assert.Equal("bad id", mismatch.Message);
        Assert.Null(CommandArgs.CheckedId(id => id == "ok" ? null : "bad id")(JsonValue.Create("ok"), "args.id"));

        var sel = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), sel);
        var ran = false;
        var services = new StubServices(sel);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        UndoCommands.Register(registry, undo, () => false, () => { });
        Assert.NotNull(registry.Get("edit.undo"));
        Assert.NotNull(registry.Get("edit.redo"));
        Assert.NotNull(registry.Get("edit.force-undo"));
        Assert.NotNull(registry.Get("edit.force-redo"));
        Assert.NotNull(registry.Get("edit.cancel-force"));

        registry.Register(new EditorCommand(
            "view.zoom-reset",
            static _ => "Reset Zoom",
            (_, _) =>
            {
                ran = true;
                return Task.FromResult<JsonNode?>(null);
            }));

        var preferences = new CorePanelTestHarness.MemoryPreferences();
        var shortcuts = new Shortcuts(new ShortcutsOptions(
            Registry: registry,
            ContextKeys: static () => new EditorContextSnapshot().ToDictionary(),
            Preferences: preferences));
        shortcuts.Register();
        Assert.True(shortcuts.Run("Ctrl+0", panelStage: false, repeat: false));
        Assert.True(ran);

        var outcome = await registry.RunAsync(
            "keymap.set",
            new JsonObject
            {
                ["command"] = "view.zoom-reset",
                ["keys"] = new JsonArray("ctrl+alt+0"),
            });
        Assert.True(outcome.Ok);
        Assert.Equal((PreferenceFile.Keymap, "bindings", "view.zoom-reset"), Assert.Single(preferences.Written).Key);
        Assert.True(shortcuts.IsRebound("view.zoom-reset"));
        Assert.Equal("Ctrl+Alt+0", Assert.Single(shortcuts.KeysOf(registry.Get("view.zoom-reset")!)));
    }

    [Fact]
    public void BuildContextExposesTokensCatalogFormattersAndCommandTooltip()
    {
        var tokens = DesignTokens.Resolve(UiThemes.BuiltinTheme("glacier")!);
        var ctx = new BuildContext(
            Tokens: tokens,
            Messages: MessageCatalog.EnUs,
            CommandTooltip: id => new UiTooltip(id));
        Assert.Equal("en-US", ctx.Locale);
        Assert.Same(MessageCatalog.EnUs.Formatters, ctx.Formatters);
        Assert.Equal("scene.save", ctx.CommandTooltip("scene.save").Title);
    }

    [Fact]
    public async Task EditorTaskPumpReportsUnexpectedExceptionsAndMarshalsContinuationsToDrainThread()
    {
        var reported = new List<EditorAsyncFailure>();
        var frameRequests = 0;
        var pump = new EditorTaskPump(f => reported.Add(f), () => Interlocked.Increment(ref frameRequests));

        // 1. Expected boundary errors are non-fatal and ignored.
        pump.RunBackground(_ => Task.FromCanceled(new CancellationToken(canceled: true)), "poll.canceled");
        pump.RunBackground(_ => Task.FromException(new IcicleError(IcicleErrorCodes.Disconnected, "bye")), "poll.disconnected");
        pump.RunBackground(_ => Task.FromException(new IOException("disk")), "poll.io");
        pump.Drain();
        Assert.Empty(reported);

        // 2. Synchronous and asynchronous unexpected exceptions are reported with context.
        pump.RunBackground(_ => throw new NullReferenceException("sync bug"), "sync.op");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int continuationThread = -1;
        pump.RunBackground(async _ =>
        {
            await gate.Task;
            continuationThread = Environment.CurrentManagedThreadId;
            throw new NullReferenceException("async bug");
        }, "async.op");

        gate.SetResult();
        await WaitUntilAsync(() => pump.PendingContinuations > 0);

        Assert.Equal(-1, continuationThread);
        var drainThread = Environment.CurrentManagedThreadId;
        pump.Drain();
        Assert.Equal(drainThread, continuationThread);
        Assert.Equal(2, reported.Count);
        Assert.Equal("sync.op", reported[0].Context);
        Assert.IsType<NullReferenceException>(reported[0].Exception);
        Assert.Equal("async.op", reported[1].Context);
        Assert.IsType<NullReferenceException>(reported[1].Exception);
        Assert.True(frameRequests > 0);
    }

    [Fact]
    public void EditorTaskPumpDrainReRequestsFrameWhenRemainingContinuationsExceedCap()
    {
        var frameRequests = 0;
        var executed = new List<int>();
        var pump = new EditorTaskPump(requestFrame: () => Interlocked.Increment(ref frameRequests));

        for (var i = 0; i < 5; i++)
        {
            var index = i;
            pump.Post(() => executed.Add(index));
        }

        frameRequests = 0;
        Assert.Equal(2, pump.Drain(maxItems: 2));
        Assert.Equal(3, pump.PendingContinuations);
        Assert.Equal(1, frameRequests);

        Assert.Equal(2, pump.Drain(maxItems: 2));
        Assert.Equal(1, pump.PendingContinuations);
        Assert.Equal(2, frameRequests);

        Assert.Equal(1, pump.Drain(maxItems: 2));
        Assert.Equal(0, pump.PendingContinuations);
        Assert.Equal(2, frameRequests);
        Assert.Equal([0, 1, 2, 3, 4], executed);
    }

    private sealed class StubServices(ISelectionStore selection) : IEditorServices
    {
        public ISelectionStore Selection { get; } = selection;
        public string World => PanelCatalog.EditedApp;
        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            Task.FromResult<JsonNode?>(null);
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec) =>
            Task.FromResult((false, default(T)));
        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);
        public void Status(Func<MessageCatalog, string> receipt) { }
        public void Toast(EditorToast toast) { }
    }
}
