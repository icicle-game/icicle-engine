using System.Text.Json.Nodes;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;

namespace Icicle.Editor.Tests;

public sealed class CommandsWhenKeymapTests
{
    private sealed class FakeServices : IEditorServices
    {
        public SelectionModel SelectionModel { get; } = new();
        public ISelectionStore Selection => SelectionModel;
        public string World { get; set; } = "main";
        public List<EditorToast> Toasts { get; } = [];
        public List<string> StatusReceipts { get; } = [];
        public Func<string, string, JsonObject?, Task<JsonNode?>>? OnCall { get; set; }
        public TaskCompletionSource<(bool Picked, object? Value)>? QuickPickGate { get; set; }
        public TaskCompletionSource<string?>? InputBoxGate { get; set; }
        public string? LastQuickPickAnchor { get; private set; }

        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            OnCall is not null ? OnCall(appId, method, parameters) : Task.FromResult<JsonNode?>(null);

        public async Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec)
        {
            LastQuickPickAnchor = spec.Anchor;
            if (QuickPickGate is null) return (false, default);
            var (picked, val) = await QuickPickGate.Task;
            return (picked, picked ? (T?)val : default);
        }

        public Task<string?> InputBoxAsync(InputBoxSpec spec) =>
            InputBoxGate is not null ? InputBoxGate.Task : Task.FromResult<string?>(null);

        public void Status(Func<MessageCatalog, string> receipt) => StatusReceipts.Add(receipt(MessageCatalog.EnUs));
        public void Toast(EditorToast toast) => Toasts.Add(toast);
    }

    [Fact]
    public void ASnapshotHasEveryContextKey()
    {
        var dict = new EditorContextSnapshot().ToDictionary();
        Assert.Equal(ContextKeyNames.All.Order(StringComparer.Ordinal), dict.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("none", dict["focusedPanel"].StringValue);
        Assert.Equal("stopped", dict["playState"].StringValue);
        Assert.Equal("move", dict["viewportTool"].StringValue);
        Assert.Equal(0.0, dict["selectionCount"].NumberValue);
    }

    [Fact]
    public void WhenClauseHandlesPrecedenceAndComparisons()
    {
        var snap = new EditorContextSnapshot(
            FocusedPanel: "viewport",
            TextInputFocus: false,
            ListFocus: true,
            PopupOpen: false,
            ModalOpen: false,
            Gesture: false,
            ProjectOpen: true,
            SceneOpen: true,
            SceneDirty: true,
            PlayState: "paused",
            InputToGame: false,
            SelectionCount: 3,
            Flying: false,
            ViewportTool: "rotate",
            CanUndo: true,
            CanRedo: false);
        var keys = snap.ToDictionary();

        // Precedence: ! > && > ||
        Assert.True(WhenClause.Parse("canUndo || canRedo && flying").Evaluate(keys));
        Assert.False(WhenClause.Parse("(canUndo || canRedo) && flying").Evaluate(keys));
        Assert.True(WhenClause.Parse("!!sceneOpen && !textInputFocus && listFocus && !popupOpen && !modalOpen && !gesture").Evaluate(keys));
        Assert.True(WhenClause.Parse("projectOpen && sceneDirty && !inputToGame && !canRedo").Evaluate(keys));
        Assert.True(WhenClause.Parse("focusedPanel == 'viewport' && playState != 'running' && viewportTool == 'rotate'").Evaluate(keys));
        Assert.True(WhenClause.Parse("selectionCount > 2 && selectionCount >= 3 && selectionCount < 4 && selectionCount <= 3.0").Evaluate(keys));
        Assert.False(WhenClause.Parse("selectionCount > 3").Evaluate(keys));

        // Type mismatch semantics match TS: non-string != 'x' is true, non-number > 0 is false.
        Assert.True(WhenClause.Parse("selectionCount != '3'").Evaluate(keys));
        Assert.False(WhenClause.Parse("focusedPanel > 0").Evaluate(keys));
        Assert.False(WhenClause.Parse("missingKey").Evaluate(keys));
        Assert.True(WhenClause.Parse("missingKey != 'viewport'").Evaluate(keys));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("(sceneOpen")]
    [InlineData("sceneOpen)")]
    [InlineData("focusedPanel == \"viewport\"")]
    [InlineData("focusedPanel == 'unterminated")]
    [InlineData("focusedPanel == 1")]
    [InlineData("selectionCount > '2'")]
    [InlineData("selectionCount > -1")]
    [InlineData("sceneOpen & projectOpen")]
    [InlineData("sceneOpen | projectOpen")]
    [InlineData("sceneOpen projectOpen")]
    [InlineData("&& sceneOpen")]
    public void WhenClauseRejectsMalformedExpressions(string source)
    {
        Assert.Throws<FormatException>(() => WhenClause.Parse(source));
    }

    [Fact]
    public void DefaultKeymapHasValidCanonicalBindingsAndExpectedRepeats()
    {
        foreach (var (id, binding) in Keymap.DefaultBindings)
        {
            Assert.True(EditorCommandRegistry.IsValidCommandId(id), $"Invalid command id {id}");
            Assert.NotNull(EditorCommandRegistry.GetCategory(id));
            Assert.NotEmpty(binding.Keys);
            foreach (var chord in binding.Keys)
                Assert.Equal(chord, Keymap.ParseChord(chord));
            if (binding.When is not null)
                _ = WhenClause.Parse(binding.When);
            // Every default keymap entry must also exist in en-US descriptions.
            Assert.True(MessageCatalog.EnUs.TryGet("descriptions", id, out _), $"Missing description for {id}");
        }

        // Ctrl+9 skips profiler and binds theme-editor.
        Assert.Equal<string>(["Ctrl+9"], Keymap.DefaultBindings["panel.focus.theme-editor"].Keys);
        Assert.False(Keymap.DefaultBindings.ContainsKey("panel.focus.profiler"));
        Assert.False(Keymap.DefaultBindings.ContainsKey("panel.focus.field-gallery"));

        var repeats = Keymap.DefaultBindings
            .Where(static kv => kv.Value.Repeat)
            .Select(static kv => kv.Key)
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal<string>(
            [
                "edit.redo", "edit.undo", "entity.move-down", "entity.move-up", "play.step", "play.step-back", "play.step-forward",
                "timeline.back-ten-frames", "timeline.forward-ten-frames", "timeline.next-frame", "timeline.previous-frame",
                "viewport.brush-larger", "viewport.brush-smaller",
            ],
            repeats);

        // Zero conflicts inside the default keymap itself.
        var all = Keymap.DefaultBindings.Select(static kv => new KeyBinding(kv.Key, kv.Value.Keys, kv.Value.When));
        Assert.Empty(Keymap.FindConflicts(all));
    }

    [Fact]
    public void ParseChordNormalizesCaseAndOrderAndRejectsMalformed()
    {
        Assert.Equal("Ctrl+Alt+Shift+Meta+K", Keymap.ParseChord("meta+shift+alt+ctrl+k"));
        Assert.Equal("Alt", Keymap.ParseChord("alt"));
        Assert.Equal("Ctrl+Shift+=", Keymap.ParseChord("shift+ctrl+="));
        Assert.Equal("Ctrl+NumpadAdd", Keymap.ParseChord("ctrl+numpadadd"));
        Assert.Equal("F24", Keymap.ParseChord("f24"));
        Assert.Equal("Ctrl+\\", Keymap.ParseChord("ctrl+\\"));

        Assert.Null(Keymap.ParseChord(""));
        Assert.Null(Keymap.ParseChord("Ctrl++"));
        Assert.Null(Keymap.ParseChord("+A"));
        Assert.Null(Keymap.ParseChord("Ctrl+Ctrl+A"));
        Assert.Null(Keymap.ParseChord("Shift+shift+Z"));
        Assert.Null(Keymap.ParseChord("Ctrl"));
        Assert.Null(Keymap.ParseChord("Super+A"));
        Assert.Null(Keymap.ParseChord("F25"));
    }

    [Fact]
    public void KeymapReadTwoStageResolutionAndConflictDetectionWork()
    {
        var read = Keymap.ReadKeymapToml("""
            [bindings]
            "scene.save" = ["shift+ctrl+s", "bad++"]
            "app.quit" = []
            "no.such-command" = ["Ctrl+X"]
            "play.toggle" = "F5"
            """, id => Keymap.DefaultBindings.ContainsKey(id));

        Assert.Equal<string>(["Ctrl+Shift+S"], read.Bindings["scene.save"]);
        Assert.Empty(read.Bindings["app.quit"]);
        Assert.Equal(3, read.Problems.Length);
        Assert.Contains(read.Problems, static p => p.Kind == KeymapProblemKind.BadShortcut && p.Id == "scene.save");
        Assert.Contains(read.Problems, static p => p.Kind == KeymapProblemKind.UnknownCommand && p.Id == "no.such-command");
        Assert.Contains(read.Problems, static p => p.Kind == KeymapProblemKind.BadShortcut && p.Id == "play.toggle");

        KeyBinding[] bindings =
        [
            new("global.default", ["Ctrl+K"], When: null, User: false),
            new("global.user", ["Ctrl+K"], When: null, User: true),
            new("panel.default", ["Ctrl+K"], When: "focusedPanel == 'viewport'", User: false),
            new("panel.other", ["Ctrl+K"], When: "focusedPanel == 'console'", User: false),
        ];

        var inViewport = new EditorContextSnapshot(FocusedPanel: "viewport").ToDictionary();
        Assert.Equal("panel.default", ShortcutResolver.ResolveTwoStage(bindings, "Ctrl+K", inViewport));
        Assert.Equal("global.user", ShortcutResolver.Resolve(bindings, "Ctrl+K", inViewport, panelStage: false));

        var toGame = new EditorContextSnapshot(FocusedPanel: "viewport", InputToGame: true).ToDictionary();
        Assert.Null(ShortcutResolver.ResolveTwoStage(bindings, "Ctrl+K", toGame));

        var conflicts = Keymap.FindConflicts(bindings);
        var conflict = Assert.Single(conflicts);
        Assert.Equal(new KeymapConflict("Ctrl+K", "global.default", "global.user"), conflict);
    }

    [Fact]
    public async Task CommandRegistryValidatesNamespacesOutcomesWhenVisibilityAndNonBlockingAsk()
    {
        // No command is in "help" yet.
        Assert.Equal(
            MessageCatalog.EnUs.KeyOrder("descriptions").Select(static id => id[..id.IndexOf('.')]).Append("help").Distinct().Order(StringComparer.Ordinal),
            EditorCommandRegistry.Namespaces.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(MessageCatalog.EnUs.KeyOrder("categories").Order(StringComparer.Ordinal), EditorCommandRegistry.Categories.Order(StringComparer.Ordinal));
        Assert.Equal("help", EditorCommandRegistry.Namespaces["help"]);
        Assert.Equal("vfx-graph", EditorCommandRegistry.GetCategory("vfx.open"));
        Assert.Equal("anim-graph", EditorCommandRegistry.GetCategory("animgraph.open"));
        Assert.Null(EditorCommandRegistry.GetCategory("unknown.op"));

        var services = new FakeServices();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), services.Selection);
        var beforeCount = 0;
        var registry = new EditorCommandRegistry(() => services, () => undo, beforeRun: () => beforeCount++);

        // Invalid registrations fail immediately.
        Assert.Throws<ArgumentException>(() => registry.Register(new EditorCommand("Bad.Id", static _ => "x", static (_, _) => Task.FromResult<JsonNode?>(null))));
        Assert.Throws<ArgumentException>(() => registry.Register(new EditorCommand("nope.run", static _ => "x", static (_, _) => Task.FromResult<JsonNode?>(null))));
        Assert.Throws<FormatException>(() => registry.Register(new EditorCommand("scene.new", static _ => "x", static (_, _) => Task.FromResult<JsonNode?>(null)) { When = "bad ==" }));
        Assert.Throws<FormatException>(() => registry.Register(new EditorCommand("scene.new", static _ => "x", static (_, _) => Task.FromResult<JsonNode?>(null)) { Keys = ["ctrl+s"] }));

        var disabledFlag = true;
        registry.Register(new EditorCommand(
            Id: "scene.save",
            Title: static m => m.Get("commands", "sceneSave"),
            Run: static (_, args) => Task.FromResult<JsonNode?>(JsonValue.Create("saved:" + args?["path"]?.GetValue<string>())))
        {
            Enabled = _ => disabledFlag ? static _ => "No open scene" : null,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject> { ["path"] = JsonSchemaValidator.StringSchema() },
                required: ["path"]),
        });
        Assert.Throws<InvalidOperationException>(() => registry.Register(new EditorCommand("scene.save", static _ => "dup", static (_, _) => Task.FromResult<JsonNode?>(null))));

        // Inherits default keymap shortcut & when & en-US description.
        var saveCmd = registry.Get("scene.save")!;
        Assert.Equal<string>(["Ctrl+S"], saveCmd.Keys);
        Assert.Equal("sceneOpen", saveCmd.When);
        Assert.False(string.IsNullOrEmpty(saveCmd.Description?.Invoke(MessageCatalog.EnUs)));

        // Unknown / disabled / invalid args / success (despite `when: "sceneOpen"` not checked on direct run!).
        var unknown = await registry.RunAsync("scene.missing");
        Assert.Equal(CommandErrorCodes.UnknownCommand, unknown.Code);

        var disabled = await registry.RunAsync("scene.save", new JsonObject { ["path"] = "a.scene" });
        Assert.Equal(CommandErrorCodes.CommandDisabled, disabled.Code);
        Assert.Equal("No open scene", disabled.Message);

        disabledFlag = false;
        var invalid = await registry.RunAsync("scene.save", new JsonObject());
        Assert.Equal(CommandErrorCodes.InvalidArgs, invalid.Code);

        var ok = await registry.RunAsync("scene.save", new JsonObject { ["path"] = "a.scene" });
        Assert.True(ok.Ok);
        Assert.Equal("saved:a.scene", ok.Result?.GetValue<string>());
        Assert.Equal(3, beforeCount);

        // Command failure produces toast + editor.command_failed.
        registry.Register(new EditorCommand(
            Id: "scene.revert",
            Title: static _ => "Revert…",
            Run: static (_, _) => throw new InvalidOperationException("disk full")));
        var failed = await registry.RunAsync("scene.revert");
        Assert.False(failed.Ok);
        Assert.Equal(CommandErrorCodes.CommandFailed, failed.Code);
        Assert.Single(services.Toasts);
        Assert.Equal("Couldn't run Revert.", services.Toasts[0].Text(MessageCatalog.EnUs));

        // Interactive ask returns prompted immediately without awaiting user input.
        var executedAfterPrompt = new TaskCompletionSource<string>();
        services.QuickPickGate = new TaskCompletionSource<(bool, object?)>();
        registry.Register(new EditorCommand(
            Id: "view.theme",
            Title: static _ => "Switch Theme",
            Run: (_, args) =>
            {
                executedAfterPrompt.TrySetResult(args!["id"]!.GetValue<string>());
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Ask = async ctx =>
            {
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    static _ => "Pick",
                    [new QuickPickItem<string>("basalt", "basalt", static _ => "Basalt")]));
                return picked ? (true, new JsonObject { ["id"] = value }) : (false, null);
            },
        });

        var prompted = await registry.RunAsync("view.theme", null, CommandSource.Button, interactive: true, anchor: "btn-theme");
        Assert.True(prompted.Ok);
        Assert.Equal("quick-pick", prompted.Result?["prompted"]?.GetValue<string>());
        Assert.Equal("btn-theme", services.LastQuickPickAnchor);
        Assert.False(executedAfterPrompt.Task.IsCompleted);

        services.QuickPickGate.SetResult((true, "basalt"));
        Assert.Equal("basalt", await executedAfterPrompt.Task);
    }

    [Fact]
    public void CommandPaletteRankerSortsRecentAndFuzzyMatches()
    {
        PaletteEntry[] entries =
        [
            new("scene.save", "文件：保存场景", "File: Save Scene"),
            new("scene.save-as", "文件：另存为…", "File: Save Scene As…"),
            new("edit.undo", "编辑：撤销", "Edit: Undo"),
        ];

        var empty = CommandPaletteRanker.Rank("", entries, ["edit.undo", "missing.id"]);
        Assert.Equal<string>(["edit.undo"], empty.Recent.Select(static r => r.Id));
        Assert.Equal(2, empty.Rest.Length);

        // Matches English label even when localized label is Chinese.
        var byEn = CommandPaletteRanker.Rank("save as", entries, []);
        Assert.Equal("scene.save-as", byEn.Rest[0].Id);

        // Recency boosts tie/close matches.
        var boosted = CommandPaletteRanker.Rank("save", entries, ["scene.save-as"]);
        Assert.Equal("scene.save-as", boosted.Rest[0].Id);
    }

    [Fact]
    public async Task ShortcutManagerHonorsRepeatFlagAndKeymapSetResetCommands()
    {
        var services = new FakeServices();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), services.Selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        var saveRuns = 0;
        var undoRuns = 0;

        registry.Register(new EditorCommand("scene.save", static _ => "Save", (_, _) =>
        {
            saveRuns++;
            return Task.FromResult<JsonNode?>(null);
        }));
        registry.Register(new EditorCommand("edit.undo", static _ => "Undo", (_, _) =>
        {
            undoRuns++;
            return Task.FromResult<JsonNode?>(null);
        }));

        var ctx = new EditorContextSnapshot(SceneOpen: true).ToDictionary();
        var manager = new ShortcutManager(registry, () => ctx, toast: services.Toast);
        manager.RegisterCommands();

        // Non-repeatable command consumes held repeat without running again.
        Assert.True(manager.Run("Ctrl+S", panelStage: false, repeat: false));
        Assert.True(manager.Run("Ctrl+S", panelStage: false, repeat: true));
        Assert.Equal(1, saveRuns);

        // Repeatable command runs on repeat.
        Assert.True(manager.Run("Ctrl+Z", panelStage: false, repeat: false));
        Assert.True(manager.Run("Ctrl+Z", panelStage: false, repeat: true));
        Assert.Equal(2, undoRuns);

        // Rebind and reset via keymap.set / keymap.reset.
        var setRes = await registry.RunAsync("keymap.set", new JsonObject
        {
            ["command"] = "scene.save",
            ["keys"] = new JsonArray("alt+s"),
        });
        Assert.True(setRes.Ok);
        Assert.True(manager.IsRebound("scene.save"));
        Assert.Equal<string>(["Alt+S"], manager.KeysOf(registry.Get("scene.save")!));

        var badChord = await registry.RunAsync("keymap.set", new JsonObject
        {
            ["command"] = "scene.save",
            ["keys"] = new JsonArray("Ctrl++"),
        });
        Assert.Equal(CommandErrorCodes.InvalidArgs, badChord.Code);

        var resetRes = await registry.RunAsync("keymap.reset", new JsonObject { ["command"] = "scene.save" });
        Assert.True(resetRes.Ok);
        Assert.False(manager.IsRebound("scene.save"));
        Assert.Equal<string>(["Ctrl+S"], manager.KeysOf(registry.Get("scene.save")!));
    }

    [Fact]
    public void WhenClauseCompiledAstMatchesDictionaryAndAllocatesZeroOnStructSnapshot()
    {
        var snap = new EditorContextSnapshot(
            FocusedPanel: "viewport",
            TextInputFocus: false,
            ListFocus: false,
            PopupOpen: false,
            ModalOpen: false,
            Gesture: false,
            ProjectOpen: true,
            SceneOpen: true,
            SceneDirty: true,
            PlayState: "paused",
            InputToGame: false,
            SelectionCount: 2,
            Flying: true,
            ViewportTool: "scale",
            CanUndo: true,
            CanRedo: false);
        var dict = snap.ToDictionary();

        string[] clauses =
        [
            "sceneOpen",
            "!textInputFocus",
            "canUndo && !canRedo",
            "canRedo || flying",
            "focusedPanel == 'viewport' && playState != 'running'",
            "focusedPanel != 'hierarchy' && viewportTool == 'scale'",
            "(popupOpen || modalOpen) || (projectOpen && sceneDirty && selectionCount >= 2)",
            "selectionCount > 1 && selectionCount < 5 && selectionCount <= 2",
            "!(gesture || listFocus || inputToGame)",
            "unknownKey",
            "!unknownKey",
            "unknownKey == 'x'",
            "unknownKey != 'x'",
            "focusedPanel",
            "selectionCount",
        ];

        foreach (var src in clauses)
        {
            var compiled = WhenClause.Parse(src);
            var expected = compiled.Evaluate(dict);
            Assert.Equal(expected, compiled.Evaluate(in snap));
            Assert.Equal(expected, WhenClause.Holds(src, in snap));
        }

        // Default parameterless struct constructor preserves documented default strings.
        var defaults = new EditorContextSnapshot();
        Assert.True(WhenClause.Holds("focusedPanel == 'none' && playState == 'stopped' && viewportTool == 'move'", in defaults));

        // Zero heap allocations when evaluating cached compiled clauses over struct snapshot.
        var allocated = Allocations.Measure(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                foreach (var src in clauses)
                    _ = WhenClause.Holds(src, in snap);
            }
        });
        Assert.Equal(0L, allocated);
    }
}
