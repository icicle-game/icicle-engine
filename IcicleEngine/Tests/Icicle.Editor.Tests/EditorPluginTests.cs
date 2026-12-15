using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Themes;
using Icicle.UI;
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
            StepAndLayout(app, 1);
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

            await RunCmdAsync(send, "lightmap.clear");
            // The call asked for the frame that applies its receipt.
            await RunUntilAsync(static () => false, 100);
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
    public async Task IdleOnDemandEditorStepsWhenAShortcutStartedCommandWritesItsStatusOffTheFrameThread()
    {
        var mainHost = new FakeMainHost { SaveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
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
            surface.Dispatch(new KeyInputEvent("main", KeyPhase.Down, "KeyS", "s", Modifiers: InputModifier.Control));
            surface.Dispatch(new KeyInputEvent("main", KeyPhase.Up, "KeyS", "s", Modifiers: InputModifier.Control));
            await RunUntilAsync(() => mainHost.MainCalls.Any(static c => c["method"]!.GetValue<string>() == "scene.save"), 1000);
            Assert.Contains(mainHost.MainCalls, static c => c["method"]!.GetValue<string>() == "scene.save");
            // Past the trailing wakes after the key press, nothing but the command's own outcome may ask for a frame.
            await RunUntilAsync(static () => false, 2000);

            var before = Steps();
            await Task.Run(() => mainHost.SaveGate.SetResult());
            await RunUntilAsync(() => Steps() > before, 500);
            Assert.True(Steps() > before, "the save's status receipt asked for no frame");
            driver.Stop();
            Assert.StartsWith("Saved", (await RpcAsync(send, EditorRpcMethods.State))!["status"]!.GetValue<string>(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task IdleOnDemandEditorStepsWhenAButtonStartedCommandOnlyRebuildsOffTheFrameThread()
    {
        var mainHost = new FakeMainHost { PickGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var (app, _) = await StartEditorAsync(
            project: null,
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

            static UiNode? FindKey(UiNode node, string key)
            {
                if (node.Key == key) return node;
                foreach (var child in node.Children ?? [])
                {
                    if (FindKey(child, key) is { } hit) return hit;
                }
                return null;
            }

            await RunUntilAsync(static () => false, 1500);
            var browse = FindKey(surface.Tree.Root, "browse")!;
            browse.OnClick!(new UiPointerEvent("browse", "browse", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
            await RunUntilAsync(() => mainHost.MainCalls.Any(static c => c["method"]!.GetValue<string>() == "host.pick_files"), 1000);
            Assert.Contains(mainHost.MainCalls, static c => c["method"]!.GetValue<string>() == "host.pick_files");
            await RunUntilAsync(static () => false, 2000);

            var before = Steps();
            await Task.Run(() => mainHost.PickGate.SetResult("/picked/games"));
            await RunUntilAsync(() => Steps() > before, 500);
            Assert.True(Steps() > before, "the picked location's rebuild asked for no frame");
            driver.Stop();
        }
    }

    [Fact]
    public async Task ARebuildFailedToastIsGoneWhenALaterRebuildSucceedsBeforeTheNextStep()
    {
        var mainHost = new FakeMainHost { RebuildError = "Game.cs(3,1): error CS1002: ; expected" };
        var (app, send) = await StartEditorAsync(project: "/fake/project", projects: new FakeProjectSession(), mainHost: mainHost);
        await using (app)
        {
            StepAndLayout(app, 3);
            // Both rebuilds finish off the frame thread, so their toast and dismiss reach the shell together on the next Step.
            await Task.Run(async () =>
            {
                try { await RunCmdAsync(send, "project.rebuild"); }
                catch (IcicleError) { }
            });
            Assert.Contains(mainHost.MainCalls, static c => c["method"]!.GetValue<string>() == "host.rebuild_app");
            mainHost.RebuildError = string.Empty;
            await Task.Run(() => RunCmdAsync(send, "project.rebuild"));
            StepAndLayout(app, 1);

            var state = (await RpcAsync(send, EditorRpcMethods.State))!;
            Assert.Equal("Rebuilt the Game with its changed code", state["status"]?.GetValue<string>());
            Assert.Empty(state["toasts"]!.AsArray());
        }
    }

    [Fact]
    public async Task AStatusWrittenOffTheFrameThreadIsAppliedByTheNextStep()
    {
        var mainHost = new FakeMainHost { SaveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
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
            surface.Dispatch(new KeyInputEvent("main", KeyPhase.Down, "KeyS", "s", Modifiers: InputModifier.Control));
            surface.Dispatch(new KeyInputEvent("main", KeyPhase.Up, "KeyS", "s", Modifiers: InputModifier.Control));
            await RunUntilAsync(() => mainHost.MainCalls.Any(static c => c["method"]!.GetValue<string>() == "scene.save"), 1000);
            await RunUntilAsync(static () => false, 2000);

            // The save finishes on the ThreadPool; without a Step its receipt must not have touched the shell's state.
            await Task.Run(() => mainHost.SaveGate.SetResult());
            Assert.True(SpinWait.SpinUntil(() => !frames.IsEmpty, 2000));
            await Task.Delay(200);
            Assert.Null((await RpcAsync(send, EditorRpcMethods.State))!["status"]);

            await RunUntilAsync(static () => false, 100);
            Assert.StartsWith("Saved", (await RpcAsync(send, EditorRpcMethods.State))!["status"]!.GetValue<string>(), StringComparison.Ordinal);
            driver.Stop();
        }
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
                c["params"]?["grid"]?.GetValue<bool>() == shown);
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

            await RunCmdAsync(send, "viewport.toggle-grid", new JsonObject { ["visible"] = false });
            await RunUntilAsync(() => GridSent(false), 3000);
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
        var server = new InspectionServer(app);
        ProtocolSend send = (msg, _) => server.HandleMessageAsync(msg);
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

        public System.Collections.Concurrent.ConcurrentQueue<JsonObject> MainCalls { get; } = new();

        /// <summary>When set, scene.save answers only once this completes.</summary>
        public TaskCompletionSource? SaveGate { get; set; }

        /// <summary>When set, the host offers host.pick_files, which answers with this folder once it completes.</summary>
        public TaskCompletionSource<string>? PickGate { get; set; }

        /// <summary>When set, host.apps lists main with this build error and host.rebuild_app fails; an empty one rebuilds fine.</summary>
        public string? RebuildError { get; set; }

        public async Task<string?> Send(string raw, CancellationToken ct = default)
        {
            var call = JsonNode.Parse(raw)!.AsObject();
            MainCalls.Enqueue(call);
            var method = call["method"]!.GetValue<string>();
            if (SaveGate is { } gate && method == "scene.save")
                await gate.Task;
            if (PickGate is { } pick && method == "host.pick_files")
            {
                var folder = await pick.Task;
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = call["id"]?.DeepClone(), ["result"] = new JsonObject { ["paths"] = new JsonArray(folder) } }.ToJsonString();
            }
            if (RebuildError is { } buildError && method is "host.apps" or "host.rebuild_app")
            {
                if (method == "host.rebuild_app" && buildError.Length > 0)
                    return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = call["id"]?.DeepClone(), ["error"] = new JsonObject { ["code"] = -32004, ["message"] = "The build failed.", ["data"] = new JsonObject { ["kind"] = IcicleErrorCodes.BadState } } }.ToJsonString();
                JsonNode apps = new JsonArray(new JsonObject { ["appId"] = "main", ["lastError"] = buildError.Length > 0 ? buildError : null });
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = call["id"]?.DeepClone(), ["result"] = method == "host.apps" ? apps : new JsonObject() }.ToJsonString();
            }
            if (PickGate is not null && method == "rpc.discover")
            {
                var methods = new JsonArray("host.project", "host.apps", "host.reveal", "host.pick_files");
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = call["id"]?.DeepClone(), ["result"] = new JsonObject { ["methods"] = new JsonArray(methods.Select(static m => (JsonNode)new JsonObject { ["name"] = m!.GetValue<string>() }).ToArray()) } }.ToJsonString();
            }
            return await HandleAsync(raw);
        }

        public Task<string?> SendOther(string raw, CancellationToken ct = default) => HandleAsync(raw);

        private Task<string?> HandleAsync(string raw)
        {
            var req = JsonNode.Parse(raw)!.AsObject();
            var id = req["id"]?.DeepClone();
            var method = req["method"]!.GetValue<string>();
            var p = req["params"] as JsonObject ?? new JsonObject();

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
                "host.apps" => new JsonObject { ["apps"] = new JsonArray() },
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
                    ["parent"] = null,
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
        public IReadOnlyList<ProjectTemplate> Templates { get; } = [new("3d", "mesh"), new("2d", "sprite")];
        public string Home => "/fake";
        public Task<OpenedProject> OpenAsync(string dir) => Task.FromResult(new OpenedProject(dir));
        public Task<string?> CreateAsync(NewProject project) => Task.FromResult<string?>(Path.Combine(project.Location, project.Name));
        public Task CloseAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<bool>> ExistsAsync(IReadOnlyList<string> paths) =>
            Task.FromResult<IReadOnlyList<bool>>(paths.Select(static _ => true).ToArray());
        public Task<BrowseResult> BrowseAsync(string dir) =>
            Task.FromResult(new BrowseResult(null, Array.Empty<string>()));
    }

    private sealed class InMemoryPreferenceStore : IUserPreferenceStore
    {
        private readonly Dictionary<PreferenceFile, JsonObject> _docs = [];

        public Exception? WatchFailure { get; init; }

        public Action? Watch(Action listener) => WatchFailure is null ? null : throw WatchFailure;

        public Task<JsonObject> ReadSettingsAsync(PreferenceFile file = PreferenceFile.Settings) =>
            Task.FromResult(_docs.TryGetValue(file, out var doc) ? (JsonObject)doc.DeepClone() : new JsonObject());

        public Task<bool> WriteSettingAsync(string table, string key, JsonNode? value, PreferenceFile file = PreferenceFile.Settings)
        {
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

        public Task<bool> WriteSettingsAsync(JsonObject doc, PreferenceFile file)
        {
            _docs[file] = (JsonObject)doc.DeepClone();
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<UserThemeFile>> ListThemesAsync() =>
            Task.FromResult<IReadOnlyList<UserThemeFile>>([]);

        public Task<string> WriteThemeAsync(string id, string text) => Task.FromResult($"/fake/themes/{id}.toml");
        public Task DeleteThemeAsync(string id) => Task.CompletedTask;
    }
}
