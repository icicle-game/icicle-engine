using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.AnimGraph;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Themes;
using Icicle.Editor.Vfx;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Tests;

public sealed partial class EditorPluginTests : IAsyncLifetime
{
    private readonly List<RealAppRig> _edited = [];
    private readonly List<App> _editors = [];
    private double _now;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var apps in _edited) await apps.DisposeAsync();
        // A failure in the background is logged under its context in brackets; the other errors are toasts a test asks for.
        Assert.All(_editors, static editor => Assert.DoesNotContain(editor.Log.Read(0, LogLevel.Error).Records, static r => r.Message.StartsWith('[')));
    }

    private static readonly ImmutableHashSet<string> ProjectSessionCommands =
    [
        "project.open",
        "project.open-recent", "project.open-turned-on",
        "project.new",
        "project.browse-location",
        "project.publish",
        "project.show-publish",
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
    public async Task CommandRegistryMatchesAll258EnUsDescriptionsWithAndWithoutProjectSession()
    {
        var expectedAll = MessageCatalog.EnUs.KeyOrder("descriptions");
        Assert.Equal(258, expectedAll.Length);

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
            Assert.Equal(258, ids.Count);
        }

        var (withoutProjectsApp, withoutProjectsSend) = await StartEditorAsync(project: "/fake/project", projects: null);
        await using (withoutProjectsApp)
        {
            var list = (await RpcAsync(withoutProjectsSend, EditorRpcMethods.Commands))!.AsArray();
            var ids = list.Select(static n => n!.AsObject()["id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var expectedBase = expectedAll.Where(id => !ProjectSessionCommands.Contains(id)).ToHashSet(StringComparer.Ordinal);

            Assert.Empty(expectedBase.Except(ids));
            Assert.Empty(ids.Except(expectedBase));
            Assert.Equal(247, ids.Count);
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
    public async Task ABakeIsKeptBesideTheOpenSceneAndUndoAlsoPutsThatFileBack()
    {
        const string file = "assets/main.lighting";
        var apps = await EditedAsync();
        byte bakes = 0;
        JsonObject Baked(JsonObject given, byte light)
        {
            Assert.Equal("assets/main.scene", given["scene"]!.GetValue<string>());
            apps.Files.WriteAsync(file, new[] { light }).GetAwaiter().GetResult();
            return new JsonObject();
        }
        apps.Faked["lightmap.bake"] = given => Baked(given, ++bakes);
        apps.Faked["lightmap.clear"] = given => Baked(given, 0);
        apps.Faked["render.bake_reflection_probes"] = given => Baked(given, 10);
        apps.Faked["render.clear_reflection_probes"] = given => Baked(given, 11);
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        await using (app)
        {
            StepAndLayout(app, 2);
            async Task<byte> AfterAsync(string command)
            {
                await RunCmdAsync(send, command);
                return Assert.Single(await apps.Files.ReadAsync(file));
            }
            Assert.Equal(1, await AfterAsync("lightmap.bake"));
            Assert.Equal(2, await AfterAsync("lightmap.bake"));
            Assert.Equal(0, await AfterAsync("lightmap.clear"));
            Assert.Equal(2, await AfterAsync("edit.undo"));
            Assert.Equal(1, await AfterAsync("edit.undo"));
            Assert.Equal(0, await AfterAsync("edit.undo"));
            Assert.Equal(1, await AfterAsync("edit.redo"));
            Assert.Equal(2, await AfterAsync("edit.redo"));
            Assert.Equal(0, await AfterAsync("edit.redo"));
            Assert.Equal(10, await AfterAsync("lightmap.bake-reflections"));
            Assert.Equal(11, await AfterAsync("lightmap.clear-reflections"));
            Assert.Equal(10, await AfterAsync("edit.undo"));
            Assert.Equal(0, await AfterAsync("edit.undo"));

            await RunCmdAsync(send, "scene.new");
            foreach (var command in new[] { "lightmap.bake", "lightmap.clear", "lightmap.bake-reflections", "lightmap.clear-reflections" })
            {
                var refused = await Assert.ThrowsAsync<IcicleError>(() => RunCmdAsync(send, command));
                Assert.Equal("editor.command_disabled", refused.Code);
            }
        }
    }

    [Fact]
    public async Task EditorRpcsKeepEnUsTextUnderZhCnLocaleAndHandleErrorsAndInput()
    {
        var (app, send) = await StartEditorAsync(
            project: "/fake/project",
            projects: new FakeProjectSession(),
            locale: "zh-CN",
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
        async () => (await StartEditorAsync(project: null, projects: new FakeProjectSession())).App,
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
        var apps = await EditedAsync();

        async Task ChangeAsync(ProtocolSend send, App app)
        {
            StepAndLayout(app, 2);
            await RunCmdAsync(send, change, JsonNode.Parse(args)!.AsObject());
            StepAndLayout(app, 3);
        }

        var (app, send) = await StartEditorAsync(project: null, projects: projects, preferences: prefs, apps: apps);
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

        var (again, sendAgain) = await StartEditorAsync(project: null, projects: projects, preferences: prefs, apps: apps);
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
        var apps = await EditedAsync();
        apps.Hold = ("world.apply", apply.Task);
        var (app, _) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        await using (app)
        {
            StepAndLayout(app, 3);
            var surface = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.WindowSurface("main")!;
            var raw = RawSend(app);
            bool Applying() => apps.Sent("world.apply").Count > 0;
            var created = RpcAsync(raw, EditorRpcMethods.RunCommand, new JsonObject { ["id"] = "entity.create-empty" });
            StepAndLayout(app, 1);
            await WaitUntilAsync(Applying);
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

    [Fact]
    public async Task AnIdleEditorOverAnIdleAppWritesNothingToItWhateverPanelIsShown()
    {
        var apps = await EditedAsync();
        apps.World().Spawn(CoreComponents.SceneId.Init("zone"), CoreComponents.Transform.Init(), VolumeComponents.Volume.Init());
        apps.World().Spawn(CoreComponents.SceneId.Init("everywhere"), VolumeComponents.Volume.Init(("flags", (uint)(VolumeFlags.Enabled | VolumeFlags.Unbound))));
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        await using (app)
        {
            StepAndLayout(app, 3);
            await RunCmdAsync(send, "viewport.cells", new JsonObject { ["count"] = 4 });
            await RunCmdAsync(send, "viewport.toggle-stats", new JsonObject { ["visible"] = true });
            await RunCmdAsync(send, "tool.move");
            await RunCmdAsync(send, "selection.set", new JsonObject { ["entities"] = new JsonArray("cube", "zone"), ["active"] = "zone" });
            await RunCmdAsync(send, "hierarchy.toggle-hidden", new JsonObject { ["entities"] = new JsonArray("lid") });
            StepAndLayout(app, 40);
            Assert.Superset(
                new HashSet<string> { "editor.gizmo:main", "editor.volumes:main", "selection", "active" },
                apps.Writes.Select(static c => c.Params?["layer"]?.GetValue<string>() ?? c.Method).ToHashSet());
            foreach (var spec in PanelCatalog.All)
            {
                await RunCmdAsync(send, $"panel.focus.{spec.Id}");
                StepAndLayout(app, 40);
                apps.Calls.Clear();
                StepAndLayout(app, 40);
                Assert.Empty(apps.Writes.Select(c => $"{spec.Id}: {c.Method} {c.Params?.ToJsonString()}"));
            }
        }
    }

    [Theory]
    [InlineData("assets.select", """{"paths": ["broken.png"]}""")]
    // The tiles of the Assets panel are built only while it is laid out.
    [InlineData("panel.focus.assets", "{}")]
    public async Task AFailureOfWorkThatTheBuildOfAPanelStartedIsLogged(string command, string args)
    {
        var apps = await EditedAsync();
        // Of a file that cannot be loaded a Panel asks for a picture only once.
        apps.Files.SetBytes("broken.png", [1, 2, 3]);
        apps.Faked["render.thumbnail"] = static _ => throw IcicleError.InvalidParams("size", "is wrong");
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        await using (app)
        {
            await RunCmdAsync(send, command, JsonNode.Parse(args)!.AsObject());
            string[] Errors() => [.. app.Log.Read(0, LogLevel.Error).Records.Select(static r => r.Message)];
            await WaitUntilAsync(() =>
            {
                StepAndLayout(app, 1);
                return Errors().Length > 0;
            });
            Assert.All(Errors(), static e => Assert.StartsWith("[thumbnails.draw]", e, StringComparison.Ordinal));
        }
        _editors.Remove(app);
    }

    [Fact]
    public async Task AnAnswerThatComesOnceTheEditorIsGoneIsDropped()
    {
        var apps = await EditedAsync();
        apps.Files.SetBytes("broken.png", [1, 2, 3]);
        SynchronizationContext? editor = null;
        apps.Faked["render.thumbnail"] = _ =>
        {
            editor = SynchronizationContext.Current;
            throw IcicleError.InvalidParams("size", "is wrong");
        };
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        await using (app)
        {
            await RunCmdAsync(send, "assets.select", new JsonObject { ["paths"] = new JsonArray("broken.png") });
            await WaitUntilAsync(() =>
            {
                StepAndLayout(app, 1);
                return editor is not null;
            });
        }
        _editors.Remove(app);

        // Where the code after an await goes on: what is thrown from here ends the process.
        editor!.Post(static _ => Assert.Fail("no frame runs any more"), null);
    }

    // A send without the stepping helper: editor.run_command answers only once something steps the Editor.
    private static ProtocolSend RawSend(App app)
    {
        var server = new InspectionServer(app);
        return (msg, _) => server.HandleMessageAsync(msg);
    }

    [Fact]
    public async Task AViewportClickWhosePickAnswersOnAnotherThreadSelectsOnlyInTheEditorsNextStep()
    {
        var apps = await EditedAsync();
        var picked = new TaskCompletionSource();
        apps.Hold = ("render.pick", picked.Task);
        apps.Faked["render.pick"] = static _ => new JsonObject { ["entity"] = 1, ["sceneId"] = "cube" };
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        await using (app)
        {
            var redraw = new CountedRedraws();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
            StepAndLayout(app, 3);
            var surface = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.WindowSurface("main")!;
            await ClickAsync(send, surface.Tree.FindKey("viewport-picture-0")!.Rect);
            StepAndLayout(app, 1);
            // Of two calls that wait for the same answer the second would hear of it on another thread again.
            Assert.Single(apps.Sent("render.pick"));
            surface.Tree.Build();

            var asked = redraw.Count;
            AnswerOnAnotherThread(picked.SetResult);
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
            await KeyAsync(send, "KeyK", "k", "ctrl");
            StepAndLayout(app, 2);
            var field = surface.State.FocusedId;
            Assert.NotNull(field);
            string Shown() => surface.DisplayTextFor(surface.Tree.FindLayout(field)!);
            await KeyAsync(send, "KeyV", "v", "ctrl");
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

    [Theory]
    [InlineData("main", "play")]
    [InlineData("play", "main")]
    public async Task AColorChosenInAnOpenPopoverStaysInTheAppItWasChosenForWhenPlayStartsOrEnds(string chosenIn, string other)
    {
        const string field = "/icicle.PointLight/color";
        var apps = await EditedAsync();
        var sessions = new Dictionary<string, AppSession> { ["main"] = apps.Main, ["play"] = apps.Game };
        foreach (var session in sessions.Values) await RealAppRig.SpawnAsync(session, "lamp", new() { ["icicle.PointLight"] = new JsonObject() });
        async Task<string> ColorAsync(string id) =>
            (await sessions[id].CallAsync("world.get_components", new JsonObject { ["entity"] = "lamp" }))!["components"]!["icicle.PointLight"]!["color"]!.ToJsonString();
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps, height: 1600);
        await using (app)
        {
            var tree = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.WindowSurface("main")!.Tree;
            LaidOutUiNode? Shown(string end) => tree.PaintList.FirstOrDefault(n => n.Id.EndsWith(end, StringComparison.Ordinal) && !tree.Motion.Leaving(n.Id));
            async Task UntilAsync(Func<bool> met)
            {
                for (var i = 0; i < 200 && !met(); i++)
                {
                    StepAndLayout(app, 1);
                    await Task.Delay(2);
                }
                Assert.True(met());
            }
            async Task PressAsync(string end)
            {
                await UntilAsync(() => Shown(end) is not null);
                // The popover slides in.
                StepAndLayout(app, 30);
                await ClickAsync(send, Shown(end)!.Rect);
                StepAndLayout(app, 1);
            }
            Task ToggleAsync() => RunCmdAsync(send, "play.toggle");

            if (chosenIn == "play") await ToggleAsync();
            await RunCmdAsync(send, "selection.set", new JsonObject { ["entities"] = new JsonArray("lamp") });
            var before = await ColorAsync(chosenIn);
            await PressAsync($"{field}/control/color/swatch");
            await PressAsync($"{field}.l/control/slider/track");
            await UntilAsync(() => ColorAsync(chosenIn).Result != before);
            var chosen = await ColorAsync(chosenIn);

            await ToggleAsync();
            StepAndLayout(app, 10);
            await RunCmdAsync(send, "selection.set", new JsonObject { ["entities"] = new JsonArray("cube") });
            StepAndLayout(app, 10);
            Assert.Null(Shown("/picker"));
            Assert.Equal((chosen, before), (await ColorAsync(chosenIn), await ColorAsync(other)));

            if (chosenIn == "main") await ToggleAsync();
            StepAndLayout(app, 10);
            Assert.Equal(chosenIn == "main" ? 1 : 0, (await RpcAsync(send, EditorRpcMethods.State))!["undo"]!["depth"]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData("k3v9t2m8qx")]
    [InlineData("#k3v9t2m8qx")]
    [InlineData("icicle.vfx:k3v9t2m8qx")]
    [InlineData("#fx/b.vfx")]
    [InlineData("#b.vfx")]
    public async Task ThePaletteFindsAnAssetByItsIdItsReferenceAndItsPath(string typed)
    {
        var apps = await EditedAsync();
        apps.Files.SetText("fx/b.vfx", $"id = \"k3v9t2m8qx\"\n{apps.Text("fx/a.vfx")}");
        apps.Files.NotifyChanged("fx/b.vfx");
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        await using (app)
        {
            StepAndLayout(app, 3);
            await RunCmdAsync(send, "palette.open", new JsonObject { ["query"] = typed });
            StepAndLayout(app, 2);

            var tree = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.WindowSurface("main")!.Tree;
            var rows = tree.PaintList.Where(static n => n.Node.Role == UiRole.ListItem && n.Id.StartsWith(Palette.CommandPalette.PaletteList, StringComparison.Ordinal));
            Assert.Equal([("fx/b.vfx", "b, VFX Effect")], rows.Select(static n => (n.Key, n.Node.Name)));
        }
    }

    [Fact]
    public async Task PlayRebuildsChangedCodeBeforeCloningMain_AndNoRebuildStartsWhileThePlayAppIsCreatedOrRuns()
    {
        var created = new TaskCompletionSource();
        var apps = await EditedAsync();
        apps.Hold = ("host.create_app", created.Task);
        var codeChanges = 0;
        apps.Faked["host.apps"] = _ => RealAppRig.HostedMain(codeChanges);
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        await using (app)
        {
            StepAndLayout(app, 3);
            int Calls(string method) => apps.Sent(method).Count;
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

            codeChanges = 1;
            var started = RunCmdAsync(RawSend(app), "play.toggle");
            StepUntil(() => Calls("host.create_app") == 1);
            Assert.Equal(1, Calls("host.rebuild_app"));

            codeChanges = 2;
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
        var apps = await EditedAsync();
        var (codeChanges, error) = (1, (string?)"CS1002: ; expected");
        apps.Faked["host.apps"] = _ => RealAppRig.HostedMain(codeChanges, error);
        apps.Faked["host.rebuild_app"] = _ => error is null ? RealAppRig.HostedMain(codeChanges)[0]!.DeepClone() : throw new IcicleError(IcicleErrorCodes.MethodFailed, error);
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        await using (app)
        {
            StepAndLayout(app, 3);
            int Calls(string method) => apps.Sent(method).Count;

            var refused = await Assert.ThrowsAsync<IcicleError>(() => RunCmdAsync(send, "play.toggle"));
            Assert.Equal(CommandErrorCodes.CommandFailed, refused.Code);
            Assert.Contains("CS1002: ; expected", refused.Message);
            Assert.Equal(0, Calls("host.create_app"));
            var state = (await RpcAsync(send, EditorRpcMethods.State))!;
            Assert.Equal("stopped", state["play"]!.GetValue<string>());
            Assert.Contains(state["toasts"]!.AsArray(), t => t!["detail"]?.GetValue<string>() == "CS1002: ; expected");

            (codeChanges, error) = (2, null);
            await RunCmdAsync(send, "play.toggle");
            Assert.Equal(1, Calls("host.create_app"));
        }
    }

    private static Task<JsonNode?> KeyAsync(ProtocolSend send, string code, string key, params string[] modifiers)
    {
        JsonNode Event(string phase) => new JsonObject
        {
            ["kind"] = "key", ["phase"] = phase, ["code"] = code, ["key"] = key, ["modifiers"] = new JsonArray([.. modifiers.Select(static m => (JsonNode)m)]),
        };
        return RpcAsync(send, EditorRpcMethods.Input, new JsonObject { ["events"] = new JsonArray(Event("down"), Event("up")) });
    }

    [Fact]
    public async Task AShortcutOfAPanelRunsWhileThatPanelHasTheFocus()
    {
        var (app, send, apps, tree) = await StartInAWindowAsync(static () => false);
        await using (app)
        {
            async Task PressAsync(string panel, string code, string key, params string[] modifiers)
            {
                await RunCmdAsync(send, $"panel.focus.{panel}");
                StepAndLayout(app, 2);
                await KeyAsync(send, code, key, modifiers);
                StepAndLayout(app, 5);
            }
            async Task<string> ToolAsync() => (await RpcAsync(send, EditorRpcMethods.State))!["context"]!["viewportTool"]!.GetValue<string>();
            bool Renaming() => tree.FindKey("hierarchy-tree-rename") is not null;

            await RunCmdAsync(send, "selection.set", new JsonObject { ["entities"] = new JsonArray("cube") });
            await PressAsync("console", "F2", "F2");
            await PressAsync("hierarchy", "KeyE", "e");
            Assert.False(Renaming());
            Assert.Equal("move", await ToolAsync());

            await PressAsync("viewport", "KeyE", "e");
            Assert.Equal("rotate", await ToolAsync());
            await PressAsync("hierarchy", "F2", "F2");
            Assert.True(Renaming());
            await KeyAsync(send, "Escape", "Escape");
            StepAndLayout(app, 5);

            await PressAsync("hierarchy", "Delete", "Delete");
            Assert.Equal("despawn", Assert.Single(apps.Sent("world.apply").SelectMany(static p => p["ops"]!.AsArray()))!["op"]!.GetValue<string>());
        }
    }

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
                (JsonNode)new JsonObject { ["kind"] = "pointer", ["phase"] = "down", ["x"] = x, ["y"] = y },
                (JsonNode)new JsonObject { ["kind"] = "pointer", ["phase"] = "up", ["x"] = x, ["y"] = y }),
        });
    }

    private async Task<(App App, ProtocolSend Send, RealAppRig Apps, UiTree Tree)> StartInAWindowAsync(Func<bool> maximized)
    {
        var apps = await EditedAsync();
        apps.Faked["host.window"] = _ => new JsonObject { ["width"] = 1280, ["height"] = 720, ["scaleFactor"] = 1, ["maximized"] = maximized(), ["fullscreen"] = false };
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), apps: apps);
        StepAndLayout(app, 3);
        return (app, send, apps, app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.WindowSurface("main")!.Tree);
    }

    [Fact]
    public async Task DraggingTheTitleBarMovesTheWindowThoughTheShellIsBuiltAgainAfterThePress()
    {
        var (app, send, apps, tree) = await StartInAWindowAsync(static () => false);
        await using (app)
        {
            async Task PointerAsync(string phase, double x, double y)
            {
                await RpcAsync(send, EditorRpcMethods.Input, new JsonObject
                {
                    ["events"] = new JsonArray((JsonNode)new JsonObject { ["kind"] = "pointer", ["phase"] = phase, ["x"] = x, ["y"] = y, ["buttons"] = phase == "up" ? 0 : 1 }),
                });
                tree.Invalidate();
                StepAndLayout(app, 1);
            }
            string[] Asked() => [.. apps.Sent("host.window_control").Select(static p => p["action"]!.GetValue<string>())];

            await PointerAsync("down", 450, 20);
            await PointerAsync("move", 452, 20);
            Assert.Empty(Asked());
            await PointerAsync("move", 460, 24);
            await PointerAsync("move", 470, 30);
            Assert.Equal(["start_move"], Asked());
            await PointerAsync("up", 470, 30);

            // The second press of a double click maximizes, and what it moves then moves nothing.
            await PointerAsync("down", 500, 20);
            await PointerAsync("up", 500, 20);
            await PointerAsync("down", 500, 20);
            await PointerAsync("move", 510, 24);
            await PointerAsync("up", 510, 24);
            Assert.Equal(["start_move", "maximize"], Asked());
        }
    }

    [Fact]
    public async Task TheWindowButtonRestoresOnceTheWindowManagerHasMaximizedTheWindow()
    {
        var maximized = false;
        var (app, _, _, tree) = await StartInAWindowAsync(() => maximized);
        await using (app)
        {
            Assert.NotNull(tree.FindKey("maximize"));

            // The window got its new size before it counted as maximized.
            tree.Width = 1600;
            StepAndLayout(app, 3);
            maximized = true;

            await WaitUntilAsync(() =>
            {
                StepAndLayout(app, 1);
                return tree.FindKey("restore") is not null;
            });
        }
    }

    [Fact]
    public async Task IdleOnDemandEditorSendsTheGridToggleToTheEditedAppWithoutAManualStep()
    {
        var apps = await EditedAsync();
        var (app, send) = await StartEditorAsync(
            project: "/fake/project",
            projects: new FakeProjectSession(),
            apps: apps,
            host: new MultithreadedHost(coreBudget: 1));
        await using (app)
        {
            var runtime = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!;
            var surface = runtime.WindowSurface("main")!;
            var frames = new System.Collections.Concurrent.ConcurrentQueue<Action<double>>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var driver = AppDriver.Start(app, frames.Enqueue, new DriveOptions(OnDemand: true));

            bool GridSent(bool shown) => apps.Sent("render.set_grid").Any(p => p["window"]?.GetValue<string>() == "main" && (p["grid"] is not null) == shown);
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

    /// <summary>A Project in which the Entity <c>lid</c> is a child of <c>cube</c>, as the Editor finds it.</summary>
    private async Task<RealAppRig> EditedAsync()
    {
        var apps = new RealAppRig(new Dictionary<string, string>
        {
            ["fx/a.vfx"] = VfxGraphModel.ToToml(VfxGraphModel.DefaultDocument()),
            ["anims/a.animgraph"] = AnimGraphModel.ToToml(AnimGraphModel.DefaultGraph(null)),
        });
        apps.Faked["host.project"] = static _ => RealAppRig.ProjectInfo(startScene: "assets/main.scene");
        apps.Faked["host.apps"] = static _ => RealAppRig.HostedMain(0);
        apps.Faked["lightmap.bake"] = static _ => new JsonObject { ["bakedEntities"] = 3, ["probeCount"] = 12 };
        apps.Faked["lightmap.clear"] = static _ => new JsonObject { ["cleared"] = true };
        _edited.Add(apps);
        await apps.StartAsync(static world =>
        {
            var cube = world.Spawn(CoreComponents.SceneId.Init("cube"), CoreComponents.Transform.Init());
            world.Spawn(CoreComponents.SceneId.Init("lid"), CoreComponents.Transform.Init(), CoreComponents.ChildOf.Init(("parent", cube)));
        });
        apps.Calls.Clear();
        return apps;
    }

    private async Task<(App App, ProtocolSend Send)> StartEditorAsync(
        string? project,
        IProjectSession? projects,
        IUserPreferenceStore? preferences = null,
        string? locale = null,
        string? notAProject = null,
        RealAppRig? apps = null,
        int width = 1280,
        int height = 720,
        IHost? host = null)
    {
        apps ??= await EditedAsync();
        var plugin = EditorPlugin.Create(new EditorPluginOptions(
            Connect: apps.Connect,
            Preferences: preferences,
            Locale: locale,
            Project: project,
            Projects: projects,
            NotAProject: notAProject));

        var app = App.Create(new AppOptions(
            Plugins: [.. CoreAndUiPlugins(), plugin],
            Host: host,
            ExecutorMode: ExecutorMode.Single));
        _editors.Add(app);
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
        var renderViews = app.World.GetObjectResource<Icicle.Render.RenderViews>(Icicle.Render.RenderViews.Resource);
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

    private void StepAndLayout(App app, int frames)
    {
        var runtime = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!;
        var surface = runtime.WindowSurface("main")!;
        for (var i = 0; i < frames; i++)
        {
            _now += 1000.0 / 60.0;
            foreach (var apps in _edited) apps.Step(_now);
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

    private sealed class FakeProjectSession : IProjectSession
    {
        public IReadOnlyList<OfferedProject> Offered { get; } = [new("3d", IconName.Mesh), new("2d", IconName.Sprite)];
        public string Home => "/fake";

        public Func<string, OpenedProject> Opened { get; init; } = static dir => new OpenedProject(dir);

        /// <summary>When set, OpenAsync answers only once this completes.</summary>
        public TaskCompletionSource? OpenGate { get; init; }

        public int Opening;

        public async Task<OpenedProject> OpenAsync(string dir, IReadOnlyList<string>? turnOn = null)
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
