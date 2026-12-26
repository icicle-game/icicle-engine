using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Themes;
using Icicle.Tests;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Tests;

public sealed partial class EditorPluginTests
{
    private static readonly ImmutableHashSet<string> ProjectSessionCommands =
    [
        "project.open",
        "project.open-recent",
        "project.new",
        "project.browse-location",
        "project.publish",
        "project.patch",
        "project.reveal-published",
        "project.close",
        "project.remove-recent",
    ];

    [GeneratedRegex(@"\.(?:Get|Format)\(\s*""([A-Za-z0-9_.-]+)""\s*,\s*""([A-Za-z0-9_.-]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex MessageKeyRegex();

    [GeneratedRegex(@"\bI18nKeys\.([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex TypedMessageKeyRegex();

    [Fact]
    public async Task CommandRegistryMatchesAll220EnUsDescriptionsWithAndWithoutProjectSession()
    {
        var expectedAll = MessageCatalog.EnUs.KeyOrder("descriptions");
        Assert.Equal(220, expectedAll.Length);

        var (withProjectsApp, withProjectsSend) = await StartEditorAsync(
            project: "/fake/project",
            projects: new FakeProjectSession());
        await using (withProjectsApp)
        {
            var list = (await RpcAsync(withProjectsSend, EditorRpcMethods.Commands))!.AsArray();
            var ids = list.Select(static n => n!.AsObject()["id"]!.GetValue<string>()).ToList();

            Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
            var actualSet = ids.ToHashSet(StringComparer.Ordinal);
            var expectedSet = expectedAll.ToHashSet(StringComparer.Ordinal);

            var missing = expectedSet.Except(actualSet).OrderBy(static s => s, StringComparer.Ordinal).ToArray();
            var extra = actualSet.Except(expectedSet).OrderBy(static s => s, StringComparer.Ordinal).ToArray();
            Assert.Empty(missing);
            Assert.Empty(extra);
            Assert.Equal(220, ids.Count);
        }

        var (withoutProjectsApp, withoutProjectsSend) = await StartEditorAsync(project: "/fake/project", projects: null);
        await using (withoutProjectsApp)
        {
            var list = (await RpcAsync(withoutProjectsSend, EditorRpcMethods.Commands))!.AsArray();
            var ids = list.Select(static n => n!.AsObject()["id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var expectedBase = expectedAll.Where(id => !ProjectSessionCommands.Contains(id)).ToHashSet(StringComparer.Ordinal);

            Assert.Empty(expectedBase.Except(ids));
            Assert.Empty(ids.Except(expectedBase));
            Assert.Equal(211, ids.Count);
        }
    }

    [Fact]
    public async Task MultiFrameBuildSwitchingPanelsThemesLocalesLayoutsSelectionUndoAndOverlaysHasNoStaleBoundaries()
    {
        var prevEnv = Environment.GetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES");
        Environment.SetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES", "1");
        try
        {
            var prefs = new InMemoryPreferenceStore();
            var (app, send) = await StartEditorAsync(
                project: "/fake/project",
                projects: new FakeProjectSession(),
                preferences: prefs,
                width: 1440,
                height: 900);
            await using (app)
            {
                StepAndLayout(app, 3);

                // Focus every one of the 11 panels across multiple frames.
                foreach (var spec in PanelCatalog.All)
                {
                    await RunCmdAsync(send, $"panel.focus.{spec.Id}");
                    StepAndLayout(app, 2);
                }

                // Switch built-in themes.
                foreach (var theme in new[] { "glacier-light", "basalt", "glacier-contrast", "glacier" })
                {
                    await RunCmdAsync(send, "view.theme", new JsonObject { ["theme"] = theme, ["persist"] = false });
                    StepAndLayout(app, 2);
                }

                // Switch published locales via view.language.
                foreach (var locale in new[] { "zh-CN", "system", "en-US" })
                {
                    await RunCmdAsync(send, "view.language", new JsonObject { ["language"] = locale });
                    StepAndLayout(app, 2);
                }

                // Switch layout presets and exercise named layout save/apply/reset/delete.
                foreach (var preset in new[] { "animate", "vfx", "default" })
                {
                    await RunCmdAsync(send, "layout.apply", new JsonObject { ["id"] = preset });
                    StepAndLayout(app, 2);
                }

                await RunCmdAsync(send, "layout.save-as", new JsonObject { ["name"] = "My Studio" });
                StepAndLayout(app, 1);
                var stateAfterSave = (await RpcAsync(send, EditorRpcMethods.State))!.AsObject();
                var layoutObj = stateAfterSave["layout"]!.AsObject();
                Assert.Equal("My Studio", layoutObj["base"]!.GetValue<string>());
                Assert.False(layoutObj["preset"]!.GetValue<bool>());
                Assert.Contains("My Studio", layoutObj["named"]!.AsArray().Select(static n => n!.GetValue<string>()));

                await RunCmdAsync(send, "layout.apply", new JsonObject { ["id"] = "animate" });
                await RunCmdAsync(send, "layout.apply", new JsonObject { ["name"] = "My Studio" });
                await RunCmdAsync(send, "layout.reset");
                await RunCmdAsync(send, "layout.delete", new JsonObject { ["name"] = "My Studio" });
                StepAndLayout(app, 2);

                // Entity selection & empty undo/redo check.
                await RunCmdAsync(send, "selection.set", new JsonObject
                {
                    ["entities"] = new JsonArray("cube"),
                    ["active"] = "cube",
                });
                StepAndLayout(app, 2);
                await RunCmdAsync(send, "entity.create-empty");
                StepAndLayout(app, 2);
                await RunCmdAsync(send, "edit.undo");
                StepAndLayout(app, 2);
                await RunCmdAsync(send, "edit.redo");
                StepAndLayout(app, 2);
                await RunCmdAsync(send, "selection.none");
                StepAndLayout(app, 1);

                // Command palette, main menu, and settings modal.
                await RunCmdAsync(send, "palette.open", new JsonObject { ["query"] = "theme" });
                StepAndLayout(app, 2);
                var paletteState = (await RpcAsync(send, EditorRpcMethods.State))!.AsObject();
                Assert.Equal("palette", paletteState["focus"]!.AsObject()["popup"]!.GetValue<string>());

                await RunCmdAsync(send, "menu.open", new JsonObject { ["path"] = new JsonArray("file") });
                StepAndLayout(app, 2);

                await RunCmdAsync(send, "settings.open", new JsonObject { ["page"] = "appearance" });
                StepAndLayout(app, 2);
                await RunCmdAsync(send, "keymap.open");
                StepAndLayout(app, 2);
                await RunCmdAsync(send, "settings.close");
                StepAndLayout(app, 2);
            }

            // Pseudo-locale en-XA session: all 11 panels build without stale boundaries and RPC stays en-US.
            var (xaApp, xaSend) = await StartEditorAsync(
                project: "/fake/project",
                projects: new FakeProjectSession(),
                locale: "en-XA",
                width: 1440,
                height: 900);
            await using (xaApp)
            {
                StepAndLayout(xaApp, 2);
                foreach (var spec in PanelCatalog.All)
                {
                    await RunCmdAsync(xaSend, $"panel.focus.{spec.Id}");
                    StepAndLayout(xaApp, 2);
                }
                var xaState = (await RpcAsync(xaSend, EditorRpcMethods.State))!.AsObject();
                Assert.Equal("en-XA", xaState["locale"]!.AsObject()["active"]!.GetValue<string>());
                var xaCmds = (await RpcAsync(xaSend, EditorRpcMethods.Commands))!.AsArray();
                var openCmd = xaCmds.Select(static n => n!.AsObject()).Single(static o => o["id"]!.GetValue<string>() == "palette.open");
                Assert.Equal(MessageCatalog.EnUs.Get("commands", "paletteOpen"), openCmd["title"]!.GetValue<string>());
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES", prevEnv);
        }
    }

    [Fact]
    public async Task EditorRpcsKeepEnUsTextUnderZhCnLocaleAndHandleErrorsAndInput()
    {
        var fakeMain = new FakeMainHost();
        var (app, send) = await StartEditorAsync(
            project: "/fake/project",
            projects: new FakeProjectSession(),
            locale: "zh-CN",
            mainHost: fakeMain,
            width: 1280,
            height: 720);
        await using (app)
        {
            StepAndLayout(app, 2);

            // editor.state reports active zh-CN locale and fixed en-US text.
            var state = (await RpcAsync(send, EditorRpcMethods.State))!.AsObject();
            Assert.Equal("zh-CN", state["locale"]!.AsObject()["active"]!.GetValue<string>());
            Assert.Equal("glacier", state["theme"]!.AsObject()["active"]!.GetValue<string>());
            Assert.NotNull(state["dockGroups"]);
            Assert.NotNull(state["context"]);

            // editor.commands stays fixed in en-US even though UI locale is zh-CN.
            var commands = (await RpcAsync(send, EditorRpcMethods.Commands))!.AsArray();
            var paletteCmd = commands
                .Select(static n => n!.AsObject())
                .Single(static o => o["id"]!.GetValue<string>() == "palette.open");
            Assert.Equal(MessageCatalog.EnUs.Get("commands", "paletteOpen"), paletteCmd["title"]!.GetValue<string>());
            Assert.Equal(MessageCatalog.EnUs.Get("descriptions", "palette.open"), paletteCmd["description"]!.GetValue<string>());

            var quitCmd = commands
                .Select(static n => n!.AsObject())
                .Single(static o => o["id"]!.GetValue<string>() == "app.quit");
            Assert.Equal(MessageCatalog.EnUs.Get("commands", "appQuit"), quitCmd["title"]!.GetValue<string>());

            // editor.theme returns active theme and fails with editor.unknown_theme on unknown id.
            var themeInfo = (await RpcAsync(send, EditorRpcMethods.Theme))!.AsObject();
            Assert.Equal("glacier", themeInfo["id"]!.GetValue<string>());
            Assert.NotNull(themeInfo["tokens"]);
            Assert.NotNull(themeInfo["contrast"]);
            var unknownThemeErr = await Assert.ThrowsAsync<IcicleError>(() =>
                RpcAsync(send, EditorRpcMethods.Theme, new JsonObject { ["id"] = "no-such-theme" }));
            Assert.Equal("editor.unknown_theme", unknownThemeErr.Code);

            // editor.run_command delegates lightmap.bake / lightmap.clear and surfaces status in en-US.
            var bakeRes = (await RpcAsync(send, EditorRpcMethods.RunCommand, new JsonObject
            {
                ["id"] = "lightmap.bake",
                ["args"] = new JsonObject { ["bounces"] = 2 },
            }))!.AsObject();
            Assert.Equal(3, bakeRes["result"]!.AsObject()["bakedEntities"]!.GetValue<int>());
            // A receipt reaches the shell on the Editor's next frame.
            StepAndLayout(app, 1);
            var stateAfterBake = (await RpcAsync(send, EditorRpcMethods.State))!.AsObject();
            Assert.Equal("Baked 3 entities and 12 probes.", stateAfterBake["status"]!.GetValue<string>());

            await RunCmdAsync(send, "lightmap.clear");
            StepAndLayout(app, 1);
            var stateAfterClear = (await RpcAsync(send, EditorRpcMethods.State))!.AsObject();
            Assert.Equal("Cleared lightmaps.", stateAfterClear["status"]!.GetValue<string>());

            var unknownCmdErr = await Assert.ThrowsAsync<IcicleError>(() =>
                RpcAsync(send, EditorRpcMethods.RunCommand, new JsonObject { ["id"] = "missing.command" }));
            Assert.Equal("editor.unknown_command", unknownCmdErr.Code);

            var disabledCmdErr = await Assert.ThrowsAsync<IcicleError>(() =>
                RpcAsync(send, EditorRpcMethods.RunCommand, new JsonObject { ["id"] = "window.toggle-fullscreen" }));
            Assert.Equal("editor.command_disabled", disabledCmdErr.Code);

            var invalidArgsErr = await Assert.ThrowsAsync<IcicleError>(() =>
                RpcAsync(send, EditorRpcMethods.RunCommand, new JsonObject
                {
                    ["id"] = "view.language",
                    ["args"] = new JsonObject { ["language"] = "xx-XX" },
                }));
            Assert.Equal("editor.invalid_args", invalidArgsErr.Code);

            // editor.ui_tree describes laid-out nodes and throws icicle.not_found for unknown root.
            var uiTree = (await RpcAsync(send, EditorRpcMethods.UiTree, new JsonObject { ["depth"] = 2 }))!.AsObject();
            Assert.Equal(1.0, uiTree["scale"]!.GetValue<double>());
            Assert.NotEmpty(uiTree["nodes"]!.AsArray());

            var missingNodeErr = await Assert.ThrowsAsync<IcicleError>(() =>
                RpcAsync(send, EditorRpcMethods.UiTree, new JsonObject { ["root"] = "shell/does-not-exist" }));
            Assert.Equal(IcicleErrorCodes.NotFound, missingNodeErr.Code);

            // editor.input queues normalized events and drains cleanly on next step.
            var queued = (await RpcAsync(send, EditorRpcMethods.Input, new JsonObject
            {
                ["events"] = new JsonArray(
                    (JsonNode)new JsonObject { ["kind"] = "pointer", ["phase"] = "move", ["x"] = 64, ["y"] = 16 },
                    (JsonNode)new JsonObject { ["kind"] = "key", ["phase"] = "down", ["code"] = "Escape", ["key"] = "Escape" }),
            }))!.AsObject();
            Assert.Equal(2, queued["queued"]!.GetValue<int>());
            var typo = await Assert.ThrowsAsync<IcicleError>(() => RpcAsync(send, EditorRpcMethods.Input, new JsonObject
            {
                ["events"] = new JsonArray(
                    (JsonNode)new JsonObject { ["kind"] = "focus", ["focused"] = true },
                    (JsonNode)new JsonObject { ["kind"] = "ime", ["phase"] = "finish", ["text"] = "a" }),
            }));
            Assert.Equal("events[1].phase", typo.Path);
            StepAndLayout(app, 1);
        }
    }

    [Fact]
    public Task EveryMethodGivesOneAnswerForEveryFormOfANumber() => ParamForms.AssertOneAnswerAsync(
        static async () => (await StartEditorAsync(project: null, projects: new FakeProjectSession())).App,
        new Dictionary<string, JsonObject>
        {
            [EditorRpcMethods.UiTree] = new() { ["depth"] = 1 },
            [EditorRpcMethods.Input] = new() { ["events"] = new JsonArray(new JsonObject { ["kind"] = "pointer", ["phase"] = "move", ["x"] = 64, ["y"] = 16 }) },
        },
        "editor");

    [Fact]
    public async Task ADepthAUiTreeCannotHoldIsRefused()
    {
        var (app, send) = await StartEditorAsync(project: null, projects: new FakeProjectSession());
        await using (app)
        {
            var error = await Assert.ThrowsAsync<IcicleError>(() => RpcAsync(send, EditorRpcMethods.UiTree, new JsonObject { ["depth"] = 1L << 32 }));
            Assert.Equal((IcicleErrorCodes.InvalidParams, "depth"), (error.Code, error.Path));
        }
    }

    [Fact]
    public async Task StartScreenTransitionsToOpenedProjectAndUpdatesSceneSession()
    {
        var session = new FakeProjectSession();
        var (app, send) = await StartEditorAsync(
            project: null,
            projects: session,
            notAProject: "/tmp/not-a-project",
            width: 1280,
            height: 720);
        await using (app)
        {
            StepAndLayout(app, 2);

            var startState = (await RpcAsync(send, EditorRpcMethods.State))!.AsObject();
            Assert.Null(startState["project"]);
            Assert.False(startState["context"]!.AsObject()["sceneOpen"]!.GetValue<bool>());

            await RunCmdAsync(send, "project.open", new JsonObject { ["path"] = "/fake/opened" });
            StepAndLayout(app, 2);

            var openedState = (await RpcAsync(send, EditorRpcMethods.State))!.AsObject();
            Assert.Equal("/fake/opened", openedState["project"]!.AsObject()["path"]!.GetValue<string>());
            Assert.Equal("opened", openedState["project"]!.AsObject()["name"]!.GetValue<string>());
            Assert.True(openedState["context"]!.AsObject()["sceneOpen"]!.GetValue<bool>());

            await RunCmdAsync(send, "project.close");
            StepAndLayout(app, 2);

            var closedState = (await RpcAsync(send, EditorRpcMethods.State))!.AsObject();
            Assert.Null(closedState["project"]);
        }
    }

    [Fact]
    public async Task EditorKeepsRunningAndShowsAnErrorToastWhenPreferenceFilesCannotBeWatched()
    {
        var prefs = new InMemoryPreferenceStore { WatchFailure = new IOException("inotify instance limit reached") };
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), preferences: prefs);
        await using (app)
        {
            StepAndLayout(app, 2);

            var toasts = (await RpcAsync(send, EditorRpcMethods.State))!.AsObject()["toasts"]!.AsArray();
            var toast = Assert.Single(toasts)!.AsObject();
            Assert.Equal("error", toast["kind"]!.GetValue<string>());
            Assert.Equal(MessageCatalog.EnUs.Get(I18nKeys.SettingsNotWatched), toast["text"]!.GetValue<string>());
            Assert.Equal("inotify instance limit reached", toast["detail"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("layout.toml", "layout.apply", """{ "id": "vfx" }""")]
    [InlineData("hierarchy.toml", "selection.set", """{ "entities": ["lid"], "active": "lid" }""")]
    [InlineData("assets.toml", "assets.toggle-view", "{}")]
    [InlineData("vfx-graph.toml", "vfx.open", """{ "path": "fx/a.vfx" }""")]
    [InlineData("anim-graph.toml", "animgraph.open", """{ "path": "anims/a.animgraph" }""")]
    [InlineData("recent.toml", "project.open", """{ "path": "/fake/other" }""")]
    public async Task AFileThatCannotBeReadIsToastedOnceWithTheReasonAndLeftAloneUntilItIsRead(string file, string change, string args)
    {
        const string bad = "not = [valid";
        var reason = Assert.ThrowsAny<FormatException>(() => TomlCodec.Parse(bad)).Message;
        var prefs = new InMemoryPreferenceStore();
        var stores = new[] { "layout.toml", "hierarchy.toml", "assets.toml", "vfx-graph.toml", "anim-graph.toml" }
            .ToDictionary(static name => name, name => new TextStore { Text = name == file ? bad : null });
        var recent = file == "recent.toml";
        if (recent) prefs.Unreadable[PreferenceFile.Recent] = new TomlSyntaxError(2, 5, reason);
        reason = recent ? prefs.Unreadable[PreferenceFile.Recent].Message : reason;
        var projects = new FakeProjectSession
        {
            Opened = dir => new OpenedProject(
                dir,
                Layout: stores["layout.toml"],
                Hierarchy: stores["hierarchy.toml"],
                VfxGraph: stores["vfx-graph.toml"],
                Assets: stores["assets.toml"],
                AnimGraph: stores["anim-graph.toml"]),
        };
        var host = new FakeMainHost { Nested = ("lid", "cube") };

        async Task ChangeAsync(ProtocolSend send, App app)
        {
            StepAndLayout(app, 2);
            await RunCmdAsync(send, change, JsonNode.Parse(args)!.AsObject());
            StepAndLayout(app, 3);
        }

        var (app, send) = await StartEditorAsync(project: null, projects: projects, preferences: prefs, mainHost: host);
        await using (app)
        {
            StepAndLayout(app, 2);
            await RunCmdAsync(send, "project.open", new JsonObject { ["path"] = "/fake/project" });
            await ChangeAsync(send, app);

            var toast = Assert.Single((await RpcAsync(send, EditorRpcMethods.State))!["toasts"]!.AsArray())!.AsObject();
            Assert.Equal("error", toast["kind"]!.GetValue<string>());
            Assert.Contains(file, toast["text"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal(reason, toast["detail"]!.GetValue<string>());

            // The file the user is to repair is as it was; a recent.toml is read again only by the next Editor.
            await app.DisposeAsync();
            if (recent)
            {
                Assert.DoesNotContain(PreferenceFile.Recent, prefs.Writes);
                return;
            }
            Assert.Equal(bad, stores[file].Text);
        }

        var (again, sendAgain) = await StartEditorAsync(project: null, projects: projects, preferences: prefs, mainHost: host);
        await using (again)
        {
            StepAndLayout(again, 2);
            await RunCmdAsync(sendAgain, "project.open", new JsonObject { ["path"] = "/fake/project" });
            stores[file].Text = " \n\t\n";
            await RunCmdAsync(sendAgain, "project.open", new JsonObject { ["path"] = "/fake/project" });
            await ChangeAsync(sendAgain, again);

            // Closing the Editor writes at once what a change still waits to have written.
            await again.DisposeAsync();
            Assert.NotEmpty(TomlCodec.Parse(stores[file].Text!));
        }
    }

    [Theory]
    [InlineData("viewport.camera-speed", """{ "speed": 7 }""")]
    [InlineData("viewport.toggle-grid", "{}")]
    [InlineData("view.ui-scale", """{ "scale": 1.25 }""")]
    public async Task ASettingThatCannotBeWrittenIsToastedOnceWithTheReasonUntilOneIsWritten(string change, string args)
    {
        var prefs = new InMemoryPreferenceStore { Unwritable = new UnauthorizedAccessException("Denied.") };
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), preferences: prefs);
        await using (app)
        {
            async Task<JsonObject[]> ChangeAsync()
            {
                await RunCmdAsync(send, change, JsonNode.Parse(args)!.AsObject());
                StepAndLayout(app, 3);
                return [.. (await RpcAsync(send, EditorRpcMethods.State))!["toasts"]!.AsArray().Select(static t => t!.AsObject())];
            }

            StepAndLayout(app, 2);
            await ChangeAsync();
            var toast = Assert.Single(await ChangeAsync());
            Assert.Null(toast["count"]);
            Assert.Equal("Couldn't save “settings.toml”. Changes to it last until the editor closes.", toast["text"]!.GetValue<string>());
            Assert.Equal("Denied.", toast["detail"]!.GetValue<string>());

            prefs.Unwritable = null;
            await ChangeAsync();
            prefs.Unwritable = new UnauthorizedAccessException("Denied.");
            Assert.Equal(2, Assert.Single(await ChangeAsync())["count"]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData(false, "Couldn't save “keymap.toml”. Changes to it last until the editor closes.")]
    [InlineData(true, "Couldn't save keymap.toml. Fix its syntax error to save to it again.")]
    public async Task APreferenceFileThatCannotBeWrittenIsToldOfUnderItsOwnNameWhateverHappensToTheOthers(bool syntax, string text)
    {
        var prefs = new InMemoryPreferenceStore();
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), preferences: prefs);
        await using (app)
        {
            async Task<string[]> ChangeAsync(string command, JsonObject args)
            {
                await RunCmdAsync(send, command, args);
                StepAndLayout(app, 3);
                return [.. (await RpcAsync(send, EditorRpcMethods.State))!["toasts"]!.AsArray()
                    .Select(static t => $"{t!["text"]}{(t["count"] is { } count ? $" x{count}" : "")}")];
            }
            Task<string[]> SettingAsync() => ChangeAsync("view.ui-scale", new JsonObject { ["scale"] = 1.25 });
            Task<string[]> ShortcutAsync() => ChangeAsync("keymap.reset", new JsonObject { ["command"] = "palette.open" });

            StepAndLayout(app, 2);
            prefs.Unreadable[PreferenceFile.Keymap] = syntax
                ? new TomlSyntaxError(2, 5, "unterminated table header")
                : new UnauthorizedAccessException("Denied.");
            Assert.Equal([text], await ShortcutAsync());
            Assert.Equal([text], await SettingAsync());
            Assert.Equal([text], await ShortcutAsync());

            prefs.Unwritable = new UnauthorizedAccessException("Denied.");
            var both = await SettingAsync();
            Assert.Equal(2, both.Length);
            Assert.Contains("Couldn't save “settings.toml”. Changes to it last until the editor closes.", both);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingALayoutFailsWhileTheLayoutsFileCannotBeRead(bool io)
    {
        Exception error = io
            ? new IOException("The file is locked by another process.")
            : new TomlSyntaxError(2, 5, "unterminated table header");
        var prefs = new InMemoryPreferenceStore();
        prefs.Unreadable[PreferenceFile.Layouts] = error;
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), preferences: prefs);
        await using (app)
        {
            StepAndLayout(app, 2);
            var toast = Assert.Single((await RpcAsync(send, EditorRpcMethods.State))!["toasts"]!.AsArray())!.AsObject();
            Assert.Equal("error", toast["kind"]!.GetValue<string>());
            Assert.Equal(
                "Couldn't read layouts.toml. Saved layouts won't be written to it until it can be read again. Delete the file to reset it.",
                toast["text"]!.GetValue<string>());
            Assert.Equal(error.Message, toast["detail"]!.GetValue<string>());

            var refused = await Assert.ThrowsAsync<IcicleError>(() =>
                RunCmdAsync(send, "layout.save-as", new JsonObject { ["name"] = "Mine" }));
            Assert.Equal("editor.command_failed", refused.Code);
            var layout = (await RpcAsync(send, EditorRpcMethods.State))!["layout"]!.AsObject();
            Assert.Empty(layout["named"]!.AsArray());
            Assert.Equal("default", layout["base"]!.GetValue<string>());

            prefs.Unreadable.Remove(PreferenceFile.Layouts);
            await RunCmdAsync(send, "layout.save-as", new JsonObject { ["name"] = "Mine" });
            layout = (await RpcAsync(send, EditorRpcMethods.State))!["layout"]!.AsObject();
            Assert.Equal(["Mine"], layout["named"]!.AsArray().Select(static n => n!.GetValue<string>()));
            Assert.Single(prefs.Writes, static f => f == PreferenceFile.Layouts);
        }
    }

    [Fact]
    public void EditorPluginSourceUsesOnlyExistingI18nKeysInEnUsAndZhCn()
    {
        var root = FindRepoRoot();
        var pluginSource = File.ReadAllText(Path.Combine(root, "Src", "Icicle.Editor", "EditorPlugin.cs"));
        var literalMatches = MessageKeyRegex().Matches(pluginSource);
        Assert.Empty(literalMatches);

        var typedMatches = TypedMessageKeyRegex().Matches(pluginSource);
        Assert.NotEmpty(typedMatches);

        var keyValues = typeof(I18nKeys)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(static f => f.IsLiteral && f.FieldType == typeof(string))
            .ToDictionary(static f => f.Name, static f => (string)f.GetRawConstantValue()!, StringComparer.Ordinal);

        var missing = new List<string>();
        foreach (Match m in typedMatches)
        {
            var ident = m.Groups[1].Value;
            if (!keyValues.TryGetValue(ident, out var fullKey))
            {
                missing.Add($"const:{ident}");
                continue;
            }
            if (!MessageCatalog.EnUs.TryGet(fullKey, out _))
                missing.Add($"en-US:{fullKey}");
            if (!MessageCatalog.ZhCn.TryGet(fullKey, out _))
                missing.Add($"zh-CN:{fullKey}");
        }

        Assert.Empty(missing);
    }

    [Fact]
    public async Task IdleOnDemandEditorStepsOnlyAFewTimes_AndWakesItselfWhenAStatusReceiptExpires()
    {
        // The Editor reads the host's wall clock while its Steps carry no time.
        var (app, send) = await StartEditorAsync(
            project: "/fake/project",
            projects: new FakeProjectSession(),
            host: new MultithreadedHost(coreBudget: 1));
        await using (app)
        {
            var runtime = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!;
            var surface = runtime.WindowSurface("main")!;
            var frames = new System.Collections.Concurrent.ConcurrentQueue<Action<double>>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var driver = AppDriver.Start(app, frames.Enqueue, new DriveOptions(OnDemand: true));
            long Steps() => app.World.GetObjectResource<StepNumber>(CoreResources.StepNumber)!.Value;

            async Task RunUntilAsync(Func<bool> done, int maxMs)
            {
                var end = clock.ElapsedMilliseconds + maxMs;
                while (!done() && clock.ElapsedMilliseconds < end)
                {
                    while (frames.TryDequeue(out var frame))
                    {
                        frame(clock.Elapsed.TotalMilliseconds);
                        surface.Tree.Build();
                        surface.Tree.Layout(runtime.Atlas.Engine);
                    }
                    await Task.Delay(5);
                }
            }

            await RunUntilAsync(static () => false, 1500);
            var settled = Steps();
            await RunUntilAsync(static () => false, 1000);
            Assert.InRange(Steps() - settled, 0, 3);

            // The call asks for the frame that runs it and applies its receipt.
            var cleared = RpcAsync(RawSend(app), EditorRpcMethods.RunCommand, new JsonObject { ["id"] = "lightmap.clear" });
            await RunUntilAsync(() => cleared.IsCompleted, 3000);
            Assert.True(cleared.IsCompleted, "lightmap.clear did not answer in the driver's frames");
            await cleared;
            Assert.Equal("Cleared lightmaps.", (await RpcAsync(send, EditorRpcMethods.State))!["status"]!.GetValue<string>());
            // Nothing but the receipt's own expiry asks for the frame that clears it.
            var status = (string?)"Cleared lightmaps.";
            for (var i = 0; i < 80 && status is not null; i++)
            {
                await RunUntilAsync(static () => false, 100);
                status = (await RpcAsync(send, EditorRpcMethods.State))!["status"]?.GetValue<string>();
            }
            Assert.Null(status);
            driver.Stop();
        }
    }

    [Fact]
    public async Task ARunCommandWhoseWriteAnswersOnAnotherThreadSelectsAndRecordsUndoOnlyInTheEditorsNextStep()
    {
        var apply = new TaskCompletionSource();
        var mainHost = new FakeMainHost { WorldApplyGate = apply };
        var (app, _) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), mainHost: mainHost);
        await using (app)
        {
            StepAndLayout(app, 3);
            var surface = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.WindowSurface("main")!;
            var raw = RawSend(app);
            bool Applying() => mainHost.MainCalls.Any(static c => c["method"]!.GetValue<string>() == "world.apply");
            var created = RpcAsync(raw, EditorRpcMethods.RunCommand, new JsonObject { ["id"] = "entity.create-empty" });
            StepAndLayout(app, 1);
            await WaitForAsync(() => !Applying());
            Assert.True(Applying());
            surface.Tree.Build();

            AnswerOnAnotherThread(apply.SetResult);
            await Task.WhenAny(created, Task.Delay(200));
            Assert.False(created.IsCompleted, "the command finished outside a Step");
            var waiting = (await RpcAsync(raw, EditorRpcMethods.State))!;
            Assert.Empty(waiting["selection"]!["entities"]!.AsArray());
            Assert.Equal(0, waiting["undo"]!["depth"]!.GetValue<int>());
            Assert.False(surface.Tree.Build(), "the created entity invalidated the Editor UI outside a Step");

            // The reply may reach the pump through a pool thread, so it can take more than one Step.
            for (var i = 0; i < 20 && !created.IsCompleted; i++)
            {
                StepAndLayout(app, 1);
                await Task.WhenAny(created, Task.Delay(50));
            }
            var sceneId = (await created.WaitAsync(TimeSpan.FromSeconds(1)))!["result"]!["sceneId"]!.GetValue<string>();
            var done = (await RpcAsync(raw, EditorRpcMethods.State))!;
            Assert.Equal([sceneId], done["selection"]!["entities"]!.AsArray().Select(static n => n!.GetValue<string>()));
            Assert.Equal(1, done["undo"]!["depth"]!.GetValue<int>());
        }
    }

    // A send without the stepping helper: editor.run_command answers only once something steps the Editor.
    private static ProtocolSend RawSend(App app)
    {
        var server = new InspectionServer(app);
        return (msg, _) => server.HandleMessageAsync(msg);
    }

    private static async Task WaitForAsync(Func<bool> pending)
    {
        for (var i = 0; i < 100 && pending(); i++)
            await Task.Delay(10);
    }

    [Fact]
    public async Task AViewportClickWhosePickAnswersOnAnotherThreadSelectsOnlyInTheEditorsNextStep()
    {
        var mainHost = new FakeMainHost { HoldPicks = true };
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), mainHost: mainHost);
        await using (app)
        {
            var redraw = new CountedRedraws();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
            StepAndLayout(app, 3);
            var surface = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.WindowSurface("main")!;
            await ClickAsync(send, surface.Tree.FindKey("viewport-picture-0")!.Rect);
            StepAndLayout(app, 1);
            Assert.Contains(mainHost.MainCalls, static c => c["method"]!.GetValue<string>() == "render.pick");
            surface.Tree.Build();

            var asked = redraw.Count;
            AnswerOnAnotherThread(() => mainHost.AnswerPicks(new JsonObject { ["entity"] = 1, ["sceneId"] = "cube" }));
            Assert.True(redraw.Count > asked, "the pick's answer asked for no frame to apply it");
            Assert.Empty((await RpcAsync(send, EditorRpcMethods.State))!["selection"]!["entities"]!.AsArray());
            Assert.False(surface.Tree.Build(), "the pick's answer invalidated the Editor UI outside a Step");

            StepAndLayout(app, 1);
            Assert.Equal(["cube"], (await RpcAsync(send, EditorRpcMethods.State))!["selection"]!["entities"]!.AsArray().Select(static n => n!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task ARecentProjectWhoseOpenAnswersOnAnotherThreadOpensOnlyInTheEditorsNextStep()
    {
        var prefs = new InMemoryPreferenceStore();
        await prefs.WriteSettingsAsync(new JsonObject
        {
            ["projects"] = new JsonArray(new JsonObject { ["path"] = "/fake/recent", ["opened"] = "2026-01-01T00:00:00.0000000Z" }),
        }, PreferenceFile.Recent);
        var opened = new TaskCompletionSource();
        var projects = new FakeProjectSession { OpenGate = opened };
        var (app, send) = await StartEditorAsync(project: null, projects: projects, preferences: prefs);
        await using (app)
        {
            StepAndLayout(app, 3);
            var surface = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.WindowSurface("main")!;
            await ClickAsync(send, surface.Tree.FindKey("row-0")!.Rect);
            StepAndLayout(app, 1);
            Assert.Equal(1, projects.Opening);
            surface.Tree.Build();

            AnswerOnAnotherThread(() => opened.SetResult());
            Assert.Null((await RpcAsync(send, EditorRpcMethods.State))!["project"]);
            Assert.False(surface.Tree.Build(), "the opened project invalidated the Editor UI outside a Step");

            StepAndLayout(app, 1);
            Assert.Equal("/fake/recent", (await RpcAsync(send, EditorRpcMethods.State))!["project"]!["path"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task APasteWhoseClipboardAnswersOnAnotherThreadInsertsOnlyInTheEditorsNextStep()
    {
        var clipboard = new TaskCompletionSource<string>();
        var (app, send) = await StartEditorAsync(
            project: "/fake/project",
            projects: new FakeProjectSession(),
            host: new MultithreadedHost(coreBudget: 1, input: new GatedClipboard(clipboard.Task)));
        await using (app)
        {
            StepAndLayout(app, 3);
            var surface = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.WindowSurface("main")!;
            await KeyAsync(send, "KeyK", "k");
            StepAndLayout(app, 2);
            var field = surface.State.FocusedId;
            Assert.NotNull(field);
            string Shown() => surface.DisplayTextFor(surface.Tree.FindLayout(field)!);
            await KeyAsync(send, "KeyV", "v");
            StepAndLayout(app, 1);
            Assert.Equal(string.Empty, Shown());
            surface.Tree.Build();

            AnswerOnAnotherThread(() => clipboard.SetResult("cube"));
            Assert.Equal(string.Empty, Shown());
            Assert.False(surface.Tree.Build(), "the pasted text invalidated the Editor UI outside a Step");

            StepAndLayout(app, 1);
            Assert.Equal("cube", Shown());
        }
    }

    [Fact]
    public async Task UndoAndTheConsolesPlaySourceFollowTheShownAppInTheStepsThatStartAndStopPlay()
    {
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession());
        await using (app)
        {
            StepAndLayout(app, 3);
            await RunCmdAsync(send, "entity.create-empty");
            await RunCmdAsync(send, "entity.create-empty");
            var raw = RawSend(app);

            static async Task<bool> RanAsync(Task<JsonNode?> call)
            {
                try
                {
                    await call.WaitAsync(TimeSpan.FromSeconds(5));
                    return true;
                }
                catch (IcicleError)
                {
                    return false;
                }
            }

            // The probes queue behind the toggle, so they run in the Step that starts or stops Play, before the Editor shows it.
            async Task<(bool Undo, bool PlayLog)> ProbeAsync(string? toggle = null)
            {
                var toggled = toggle is null ? Task.FromResult<JsonNode?>(null) : RunCmdAsync(raw, toggle);
                var undo = RanAsync(RunCmdAsync(raw, "edit.undo"));
                var playLog = RanAsync(RunCmdAsync(raw, "console.source", new JsonObject { ["source"] = "play" }));
                StepAndLayout(app, 1);
                await toggled.WaitAsync(TimeSpan.FromSeconds(5));
                return (await undo, await playLog);
            }

            Assert.Equal((true, false), await ProbeAsync("play.toggle"));
            Assert.Equal((false, true), await ProbeAsync());
            Assert.Equal((false, true), await ProbeAsync("play.toggle"));
            Assert.Equal((true, false), await ProbeAsync());
            Assert.Equal(0, (await RpcAsync(send, EditorRpcMethods.State))!["undo"]!["depth"]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task PlayRebuildsChangedCodeBeforeCloningMain_AndNoRebuildStartsWhileThePlayAppIsCreatedOrRuns()
    {
        var created = new TaskCompletionSource();
        var mainHost = new FakeMainHost { CreateAppGate = created };
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), mainHost: mainHost);
        await using (app)
        {
            StepAndLayout(app, 3);
            int Calls(string method) => mainHost.MainCalls.Count(c => c["method"]!.GetValue<string>() == method);
            void StepUntil(Func<bool> done)
            {
                for (var i = 0; i < 200 && !done(); i++) StepAndLayout(app, 1);
                Assert.True(done());
            }
            // The rebuild check runs on every answer to the Editor's poll of host.apps.
            void StepUntilCodeIsPolled()
            {
                var polled = Calls("host.apps");
                StepUntil(() => Calls("host.apps") > polled);
            }

            mainHost.CodeChanges = 1;
            var started = RunCmdAsync(RawSend(app), "play.toggle");
            StepUntil(() => Calls("host.create_app") == 1);
            Assert.Equal(1, Calls("host.rebuild_app"));

            mainHost.CodeChanges = 2;
            StepUntilCodeIsPolled();
            Assert.Equal(1, Calls("host.rebuild_app"));
            var asked = await Assert.ThrowsAsync<IcicleError>(() => RunCmdAsync(send, "project.rebuild"));
            Assert.Equal(CommandErrorCodes.CommandDisabled, asked.Code);

            created.SetResult();
            // The reply reaches the pump through a pool thread, so it can take more than one Step.
            for (var i = 0; i < 100 && !started.IsCompleted; i++)
            {
                StepAndLayout(app, 1);
                await Task.WhenAny(started, Task.Delay(50));
            }
            await started.WaitAsync(TimeSpan.FromSeconds(1));
            StepUntilCodeIsPolled();
            Assert.Equal(1, Calls("host.rebuild_app"));

            await RunCmdAsync(send, "play.toggle");
            StepUntil(() => Calls("host.rebuild_app") == 2);
        }
    }

    [Fact]
    public async Task PlayIsRefusedWithTheBuildErrorWhileTheLatestCodeDoesNotBuild()
    {
        var mainHost = new FakeMainHost { CodeChanges = 1, BuildError = "CS1002: ; expected" };
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), mainHost: mainHost);
        await using (app)
        {
            StepAndLayout(app, 3);
            int Calls(string method) => mainHost.MainCalls.Count(c => c["method"]!.GetValue<string>() == method);

            var refused = await Assert.ThrowsAsync<IcicleError>(() => RunCmdAsync(send, "play.toggle"));
            Assert.Equal(CommandErrorCodes.CommandFailed, refused.Code);
            Assert.Contains("CS1002: ; expected", refused.Message);
            Assert.Equal(0, Calls("host.create_app"));
            var state = (await RpcAsync(send, EditorRpcMethods.State))!;
            Assert.Equal("stopped", state["play"]!.GetValue<string>());
            Assert.Contains(state["toasts"]!.AsArray(), t => t!["detail"]?.GetValue<string>() == "CS1002: ; expected");

            mainHost.BuildError = null;
            mainHost.CodeChanges = 2;
            await RunCmdAsync(send, "play.toggle");
            Assert.Equal(1, Calls("host.create_app"));
        }
    }

    private static Task<JsonNode?> KeyAsync(ProtocolSend send, string code, string key) =>
        RpcAsync(send, EditorRpcMethods.Input, new JsonObject
        {
            ["events"] = new JsonArray(
                (JsonNode)new JsonObject { ["kind"] = "key", ["phase"] = "down", ["code"] = code, ["key"] = key, ["modifiers"] = new JsonArray("ctrl") },
                (JsonNode)new JsonObject { ["kind"] = "key", ["phase"] = "up", ["code"] = code, ["key"] = key, ["modifiers"] = new JsonArray("ctrl") }),
        });

    private sealed class GatedClipboard(Task<string> text) : IHostInput
    {
        public IReadOnlyList<HostInputEvent> Drain() => [];
        public Task<string> ReadClipboardAsync(CancellationToken cancellationToken = default) => text;
    }

    private sealed class CountedRedraws : IRedrawRequest
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Request() => Interlocked.Increment(ref _count);
    }

    // Completes a host reply on a thread of its own and waits for it, so continuations that ignore the Editor's pump run first.
    private static void AnswerOnAnotherThread(Action answer)
    {
        var thread = new Thread(() => answer());
        thread.Start();
        thread.Join();
    }

    private static Task<JsonNode?> ClickAsync(ProtocolSend send, LayoutRect at)
    {
        var (x, y) = (at.X + at.Width / 2, at.Y + at.Height / 2);
        return RpcAsync(send, EditorRpcMethods.Input, new JsonObject
        {
            ["events"] = new JsonArray(
                (JsonNode)new JsonObject { ["kind"] = "pointer", ["phase"] = "move", ["x"] = x, ["y"] = y },
                (JsonNode)new JsonObject { ["kind"] = "pointer", ["phase"] = "down", ["x"] = x, ["y"] = y },
                (JsonNode)new JsonObject { ["kind"] = "pointer", ["phase"] = "up", ["x"] = x, ["y"] = y }),
        });
    }

    [Fact]
    public async Task IdleOnDemandEditorSendsTheGridToggleToTheEditedAppWithoutAManualStep()
    {
        var mainHost = new FakeMainHost();
        var (app, send) = await StartEditorAsync(
            project: "/fake/project",
            projects: new FakeProjectSession(),
            mainHost: mainHost,
            host: new MultithreadedHost(coreBudget: 1));
        await using (app)
        {
            var runtime = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!;
            var surface = runtime.WindowSurface("main")!;
            var frames = new System.Collections.Concurrent.ConcurrentQueue<Action<double>>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var driver = AppDriver.Start(app, frames.Enqueue, new DriveOptions(OnDemand: true));

            bool GridSent(bool shown) => mainHost.MainCalls.Any(c =>
                c["method"]!.GetValue<string>() == "render.set_grid" &&
                c["params"]?["window"]?.GetValue<string>() == "main" &&
                (c["params"]!["grid"] is not null) == shown);
            async Task RunUntilAsync(Func<bool> done, int maxMs)
            {
                var end = clock.ElapsedMilliseconds + maxMs;
                while (!done() && clock.ElapsedMilliseconds < end)
                {
                    while (frames.TryDequeue(out var frame))
                    {
                        frame(clock.Elapsed.TotalMilliseconds);
                        surface.Tree.Build();
                        surface.Tree.Layout(runtime.Atlas.Engine);
                    }
                    await Task.Delay(5);
                }
            }

            await RunUntilAsync(() => GridSent(true), 3000);
            Assert.True(GridSent(true));
            await RunUntilAsync(static () => false, 1500);

            var hidden = RpcAsync(RawSend(app), EditorRpcMethods.RunCommand, new JsonObject
            {
                ["id"] = "viewport.toggle-grid",
                ["args"] = new JsonObject { ["visible"] = false },
            });
            await RunUntilAsync(() => hidden.IsCompleted && GridSent(false), 3000);
            Assert.True(hidden.IsCompleted, "viewport.toggle-grid did not answer in the driver's frames");
            await hidden;
            Assert.True(GridSent(false));
            driver.Stop();
        }
    }

    private static async Task<(App App, ProtocolSend Send)> StartEditorAsync(
        string? project,
        IProjectSession? projects,
        IUserPreferenceStore? preferences = null,
        string? locale = null,
        string? notAProject = null,
        FakeMainHost? mainHost = null,
        int width = 1280,
        int height = 720,
        IHost? host = null)
    {
        mainHost ??= new FakeMainHost();
        var plugin = EditorPlugin.Create(new EditorPluginOptions(
            Connect: appId => appId == PanelCatalog.EditedApp ? mainHost.Send : mainHost.SendOther,
            Preferences: preferences,
            Locale: locale,
            Project: project,
            Projects: projects,
            NotAProject: notAProject));

        var app = App.Create(new AppOptions(
            Plugins: [.. CoreAndUiPlugins(), plugin],
            Host: host,
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();

        var runtime = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!;
        var surface = runtime.WindowSurface("main");
        if (surface is not null)
        {
            surface.Tree.Width = width;
            surface.Tree.Height = height;
            surface.Tree.Build();
            surface.Tree.Layout(runtime.Atlas.Engine);
        }

        // No GPU host is attached in unit tests, so disable render view extraction while stepping the Editor App.
        var renderViews = app.World.GetObjectResource<Icicle.Render.Extract.RenderViews>(Icicle.Render.Extract.RenderViews.Resource);
        if (renderViews is not null) renderViews.Enabled = false;
        var raw = RawSend(app);
        // editor.run_command runs in the Editor's next Step, and nothing else steps this App, so a pending call steps it.
        ProtocolSend send = async (msg, ct) =>
        {
            var reply = raw(msg, ct);
            for (var i = 0; i < 500 && !reply.IsCompleted; i++)
            {
                StepAndLayout(app, 1);
                await Task.WhenAny(reply, Task.Delay(20, ct));
            }
            return await reply.WaitAsync(TimeSpan.FromSeconds(1), ct);
        };
        return (app, send);
    }

    private static IReadOnlyList<PluginRef> CoreAndUiPlugins()
    {
        var list = new List<PluginRef> { InspectionPlugin.Instance };
        foreach (var req in UiPlugin.Plugin.Requires) list.Add(req);
        list.Add(UiPlugin.Plugin);
        return list;
    }

    private static void StepAndLayout(App app, int frames)
    {
        var runtime = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!;
        var surface = runtime.WindowSurface("main")!;
        for (var i = 0; i < frames; i++)
        {
            app.Step(1f / 60f);
            surface.Tree.Build();
            surface.Tree.Layout(runtime.Atlas.Engine);
        }
    }

    private static async Task<JsonNode?> RpcAsync(ProtocolSend send, string method, JsonObject? parameters = null)
    {
        var client = new ProtocolClient(send);
        return await client.CallAsync(method, parameters ?? new JsonObject());
    }

    private static Task<JsonNode?> RunCmdAsync(ProtocolSend send, string id, JsonObject? args = null)
    {
        var payload = new JsonObject { ["id"] = id };
        if (args is not null) payload["args"] = args;
        return RpcAsync(send, EditorRpcMethods.RunCommand, payload);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate IcicleEngine.slnx.");
    }

    private sealed class FakeMainHost
    {
        private long _nextEntity = 10;
        private readonly List<(ulong Id, string SceneId)> _entities = [(1, "cube")];

        /// <summary>One more Entity, under an existing one.</summary>
        public (string SceneId, string Parent)? Nested
        {
            get => _nested;
            init
            {
                _nested = value;
                if (value is { } nested) _entities.Add((2, nested.SceneId));
            }
        }

        private (string SceneId, string Parent)? _nested;

        public System.Collections.Concurrent.ConcurrentQueue<JsonObject> MainCalls { get; } = new();

        private readonly System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource<JsonObject>> _heldPicks = new();

        /// <summary>When set, every render.pick waits until <see cref="AnswerPicks"/> answers it.</summary>
        public bool HoldPicks { get; init; }

        /// <summary>Answers every held render.pick with <paramref name="record"/>, completing each reply on the calling thread.</summary>
        public void AnswerPicks(JsonObject record)
        {
            while (_heldPicks.TryDequeue(out var held))
                held.SetResult((JsonObject)record.DeepClone());
        }

        /// <summary>When set, world.apply answers only once this completes.</summary>
        public TaskCompletionSource? WorldApplyGate { get; set; }

        /// <summary>When set, host.create_app answers only once this completes.</summary>
        public TaskCompletionSource? CreateAppGate { get; init; }

        /// <summary>The code change count host.apps reports for main; zero reports no change.</summary>
        public int CodeChanges { get; set; }

        /// <summary>When set, host.rebuild_app fails and host.apps reports this as main's last build error.</summary>
        public string? BuildError { get; set; }

        public async Task<string?> Send(string raw, CancellationToken ct = default)
        {
            var call = JsonNode.Parse(raw)!.AsObject();
            MainCalls.Enqueue(call);
            var method = call["method"]!.GetValue<string>();
            if (HoldPicks && method == "render.pick")
            {
                // Like a real transport, each reply completes on the answering thread: one completion per call, since
                // a task's second awaiter runs on the ThreadPool, and no resuming on the calling Editor pump, since
                // ProtocolClient's ConfigureAwait(false) continuation would then hop through the ThreadPool too.
                var held = new TaskCompletionSource<JsonObject>();
                _heldPicks.Enqueue(held);
                var record = await held.Task.ConfigureAwait(false);
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = call["id"]?.DeepClone(), ["result"] = record.DeepClone() }.ToJsonString();
            }
            if (WorldApplyGate is { } applyGate && method == "world.apply")
                await applyGate.Task;
            if (CreateAppGate is { } createGate && method == "host.create_app")
                await createGate.Task;
            return await HandleAsync(raw);
        }

        public Task<string?> SendOther(string raw, CancellationToken ct = default) => HandleAsync(raw);

        private Task<string?> HandleAsync(string raw)
        {
            var req = JsonNode.Parse(raw)!.AsObject();
            var id = req["id"]?.DeepClone();
            var method = req["method"]!.GetValue<string>();
            var p = req["params"] as JsonObject ?? new JsonObject();
            CorePanelTestHarness.EngineSchemas.Check(method, p);
            if (method == "host.rebuild_app" && BuildError is not null)
            {
                return Task.FromResult<string?>(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = -32010, ["message"] = "build failed" },
                }.ToJsonString());
            }

            JsonNode? result = method switch
            {
                "rpc.discover" => new JsonObject
                {
                    ["methods"] = new JsonArray(
                        (JsonNode)new JsonObject { ["name"] = "host.project" },
                        (JsonNode)new JsonObject { ["name"] = "host.apps" },
                        (JsonNode)new JsonObject { ["name"] = "host.reveal" }),
                },
                "host.project" => new JsonObject
                {
                    ["name"] = "FakeProject",
                    ["assets"] = "assets",
                    ["code"] = "src",
                    ["startScene"] = "assets/main.scene",
                    ["startScenePath"] = "assets/main.scene",
                },
                "host.apps" => new JsonArray(
                    (JsonNode)new JsonObject { ["appId"] = "main", ["instance"] = "i1", ["codeChanges"] = CodeChanges, ["lastError"] = BuildError }),
                "world.changes" => new JsonObject
                {
                    ["cursor"] = "1.0",
                    ["reset"] = false,
                    ["spawned"] = new JsonArray(),
                    ["despawned"] = new JsonArray(),
                    ["changed"] = new JsonArray(),
                },
                "world.list_entities" or "world.query" => BuildEntityList(),
                "world.hierarchy" => BuildHierarchy(),
                "world.schema" => new JsonObject
                {
                    ["components"] = new JsonArray(),
                    ["resources"] = new JsonArray(),
                },
                "world.get_components" => new JsonObject { ["components"] = new JsonObject() },
                "world.apply" => HandleWorldApply(p),
                "asset.list" => new JsonObject { ["assets"] = new JsonArray(), ["files"] = new JsonArray() },
                "asset.file_changes" => new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() },
                "asset.jobs" => new JsonObject { ["done"] = 0, ["total"] = 0 },
                "log.read" => new JsonObject { ["cursor"] = 0, ["records"] = new JsonArray() },
                "render.adapter" => new JsonObject { ["name"] = "llvmpipe", ["tier"] = "software", ["fallback"] = true },
                "render.view_info" => new JsonObject { ["fps"] = 60.0 },
                "render.list_windows" => new JsonObject { ["windows"] = new JsonArray("main") },
                "lightmap.bake" => new JsonObject { ["bakedEntities"] = 3, ["probeCount"] = 12 },
                "lightmap.clear" => new JsonObject { ["cleared"] = true },
                _ => new JsonObject(),
            };

            var resp = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = result,
            };
            return Task.FromResult<string?>(resp.ToJsonString());
        }

        private JsonObject BuildEntityList()
        {
            var arr = new JsonArray();
            foreach (var (eid, sid) in _entities)
            {
                arr.Add((JsonNode)new JsonObject
                {
                    ["entity"] = eid,
                    ["sceneId"] = sid,
                    ["components"] = new JsonArray("icicle.Transform"),
                });
            }
            return new JsonObject { ["entities"] = arr };
        }

        private JsonObject BuildHierarchy()
        {
            var arr = new JsonArray();
            foreach (var (eid, sid) in _entities)
            {
                arr.Add((JsonNode)new JsonObject
                {
                    ["entity"] = eid,
                    ["sceneId"] = sid,
                    ["parent"] = _nested is { } nested && nested.SceneId == sid ? _entities.First(e => e.SceneId == nested.Parent).Id : null,
                    ["components"] = new JsonArray("icicle.Transform"),
                });
            }
            return new JsonObject { ["entities"] = arr, ["cursor"] = 1 };
        }

        private JsonObject HandleWorldApply(JsonObject p)
        {
            var inverse = new JsonArray();
            if (p["ops"] is JsonArray ops)
            {
                foreach (var item in ops)
                {
                    if (item is not JsonObject op) continue;
                    var kind = op["op"]?.GetValue<string>();
                    if (kind == "spawn")
                    {
                        var eid = (ulong)Interlocked.Increment(ref _nextEntity);
                        var sid = op["sceneId"]?.GetValue<string>() ?? $"entity-{eid}";
                        _entities.Add((eid, sid));
                        inverse.Add((JsonNode)new JsonObject { ["op"] = "despawn", ["entity"] = sid });
                    }
                    else if (kind == "despawn")
                    {
                        var sid = op["entity"]?.GetValue<string>();
                        if (sid is not null)
                        {
                            _entities.RemoveAll(e => e.SceneId == sid);
                            inverse.Add((JsonNode)new JsonObject
                            {
                                ["op"] = "spawn",
                                ["sceneId"] = sid,
                                ["components"] = new JsonObject(),
                            });
                        }
                    }
                }
            }
            return new JsonObject { ["inverse"] = inverse };
        }
    }

    private sealed class FakeProjectSession : IProjectSession
    {
        public IReadOnlyList<ProjectTemplate> Templates { get; } = [new("3d", IconName.Mesh), new("2d", IconName.Sprite)];
        public string Home => "/fake";

        public Func<string, OpenedProject> Opened { get; init; } = static dir => new OpenedProject(dir);

        /// <summary>When set, OpenAsync answers only once this completes.</summary>
        public TaskCompletionSource? OpenGate { get; init; }

        public int Opening;

        public async Task<OpenedProject> OpenAsync(string dir)
        {
            Interlocked.Increment(ref Opening);
            // Answers on the completing thread, as a real Project session does, not on the Editor pump that called it.
            if (OpenGate is { } gate) await gate.Task.ConfigureAwait(false);
            return Opened(dir);
        }

        public Task<string?> CreateAsync(NewProject project) => Task.FromResult<string?>(Path.Combine(project.Location, project.Name));
        public Task CloseAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<bool>> ExistsAsync(IReadOnlyList<string> paths) =>
            Task.FromResult<IReadOnlyList<bool>>(paths.Select(static _ => true).ToArray());
        public Task<BrowseResult> BrowseAsync(string dir) =>
            Task.FromResult(new BrowseResult(null, Array.Empty<string>()));
    }

    private sealed class TextStore : ILayoutStore
    {
        public string? Text { get; set; }
        public Task<string?> ReadAsync() => Task.FromResult(Text);
        public Task WriteAsync(string text)
        {
            Text = text;
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryPreferenceStore : IUserPreferenceStore
    {
        private readonly Dictionary<PreferenceFile, JsonObject> _docs = [];

        public Exception? WatchFailure { get; init; }
        public Dictionary<PreferenceFile, Exception> Unreadable { get; } = [];
        public Exception? Unwritable { get; set; }
        public List<PreferenceFile> Reads { get; } = [];
        public List<PreferenceFile> Writes { get; } = [];
        public Action? Listener { get; private set; }

        public Action? Watch(Action listener)
        {
            if (WatchFailure is not null) throw WatchFailure;
            Listener = listener;
            return null;
        }

        public Task<JsonObject> ReadSettingsAsync(PreferenceFile file = PreferenceFile.Settings)
        {
            lock (Reads) Reads.Add(file);
            return Unreadable.TryGetValue(file, out var error)
                ? Task.FromException<JsonObject>(error)
                : Task.FromResult(_docs.TryGetValue(file, out var doc) ? (JsonObject)doc.DeepClone() : new JsonObject());
        }

        public Task<bool> WriteSettingAsync(string table, string key, JsonNode? value, PreferenceFile file = PreferenceFile.Settings)
        {
            // Like the real store, which reads the file again before it sets one entry in it.
            if (Unreadable.TryGetValue(file, out var error))
                return error is TomlSyntaxError ? Task.FromResult(false) : Task.FromException<bool>(error);
            if (Unwritable is not null) return Task.FromException<bool>(Unwritable);
            Writes.Add(file);
            if (!_docs.TryGetValue(file, out var doc))
            {
                doc = new JsonObject();
                _docs[file] = doc;
            }
            if (doc[table] is not JsonObject tbl)
            {
                tbl = new JsonObject();
                doc[table] = tbl;
            }
            if (value is null) tbl.Remove(key);
            else tbl[key] = value.DeepClone();
            return Task.FromResult(true);
        }

        public Task WriteSettingsAsync(JsonObject doc, PreferenceFile file)
        {
            Writes.Add(file);
            _docs[file] = (JsonObject)doc.DeepClone();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<UserThemeFile>> ListThemesAsync() =>
            Task.FromResult<IReadOnlyList<UserThemeFile>>([]);

        public Task<string> WriteThemeAsync(string id, string text) => Task.FromResult($"/fake/themes/{id}.toml");
        public Task DeleteThemeAsync(string id) => Task.CompletedTask;
    }
}
