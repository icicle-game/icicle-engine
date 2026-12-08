using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.AnimGraph;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class AnimGraphTests
{
    [Fact]
    public void AnimGraphModelRoundTripsFullTomlIncludingBlendTreesTransitionsParametersAndLayersWithAvatarMask()
    {
        const string sourceToml = """
            format = "icicle.animationGraph@1"
            defaultState = "locomotion"

            [[parameters]]
            name = "speed"
            type = "float"
            default = 0.5

            [[parameters]]
            name = "strafe"
            type = "float"

            [[parameters]]
            name = "aiming"
            type = "bool"

            [[parameters]]
            name = "jump"
            type = "trigger"

            [[parameters]]
            name = "upperWeight"
            type = "float"
            default = 0.75

            [[states]]
            name = "idle"
            clip = "icicle.animationClip:anims/idle.anim"
            mode = "loop"

            [[states]]
            name = "locomotion"
            blendType = "1d"
            param = "speed"
            [[states.children]]
            clip = "icicle.animationClip:anims/idle.anim"
            threshold = 0.0
            [[states.children]]
            clip = "icicle.animationClip:anims/run.anim"
            threshold = 1.0
            speed = 1.2

            [[states]]
            name = "strafe2d"
            blendType = "2d"
            paramX = "strafe"
            paramY = "speed"
            [[states.children]]
            clip = "icicle.animationClip:anims/left.anim"
            x = -1.0
            y = 0.0
            [[states.children]]
            clip = "icicle.animationClip:anims/right.anim"
            x = 1.0
            y = 0.0

            [[transitions]]
            from = "locomotion"
            to = "idle"
            duration = 0.25
            exitTime = 0.9
            [[transitions.conditions]]
            param = "speed"
            op = "lt"
            value = 0.05

            [[transitions]]
            from = "*"
            to = "strafe2d"
            duration = 0.15
            [[transitions.conditions]]
            param = "jump"
            op = "set"

            [[layers]]
            name = "upper_body"
            blendMode = "additive"
            weight = 0.8
            weightParam = "upperWeight"
            defaultState = "aim"
            [layers.mask]
            include = ["Spine*", "Arm_*"]
            exclude = ["Arm_L/Finger*"]
            [[layers.states]]
            name = "aim"
            clip = "icicle.animationClip:anims/aim.anim"
            [[layers.states]]
            name = "fire"
            clip = "icicle.animationClip:anims/fire.anim"
            mode = "once"
            [[layers.transitions]]
            from = "aim"
            to = "fire"
            duration = 0.1
            [[layers.transitions.conditions]]
            param = "aiming"
            op = "eq"
            value = 1.0
            """;

        var parsed = AnimGraphModel.ParseToml(sourceToml, "assets/hero.animgraph");
        Assert.Equal("locomotion", parsed.DefaultState);
        Assert.Equal(5, parsed.Parameters.Count);
        Assert.Equal(3, parsed.States.Count);
        Assert.Equal(AnimationStateKind.Blend1D, parsed.States[1].Kind);
        Assert.Equal(AnimationStateKind.Blend2D, parsed.States[2].Kind);
        Assert.Equal(2, parsed.Transitions.Count);
        Assert.Single(parsed.Layers);
        Assert.Equal("upper_body", parsed.Layers[0].Name);
        Assert.Equal(AnimationLayerBlendMode.Additive, parsed.Layers[0].BlendMode);
        Assert.Equal(0.8f, parsed.Layers[0].Weight);
        Assert.Equal("upperWeight", parsed.Layers[0].WeightParam);
        Assert.Equal(["Spine*", "Arm_*"], parsed.Layers[0].Mask!.Include);
        Assert.Equal(["Arm_L/Finger*"], parsed.Layers[0].Mask!.Exclude);

        var emitted = AnimGraphModel.ToToml(parsed);
        var reparsed = AnimGraphModel.ParseToml(emitted, "assets/hero.animgraph");
        Assert.True(JsonUtil.DeepEquals(AnimGraphModel.ToJson(parsed), AnimGraphModel.ToJson(reparsed)));
    }

    [Fact]
    public void AnimGraphModelImmutableEditsMaintainCodecValidityAcrossStatesTransitionsParamsAndLayers()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");

        // Add Clip, Blend1D (auto-adds float param), and Blend2D states.
        (graph, var walkName) = AnimGraphModel.WithAddedState(graph, layerIndex: 0, desiredName: "walk", kind: AnimationStateKind.Clip);
        (graph, var blend1d) = AnimGraphModel.WithAddedState(graph, layerIndex: 0, desiredName: "move1d", kind: AnimationStateKind.Blend1D);
        (graph, var blend2d) = AnimGraphModel.WithAddedState(graph, layerIndex: 0, desiredName: "move2d", kind: AnimationStateKind.Blend2D);
        Assert.Equal(4, graph.States.Count);
        Assert.Contains(graph.Parameters, static p => p.Type == AnimationParameterType.Float);

        // Add bidirectional transitions and reorder priority.
        (graph, var t0) = AnimGraphModel.WithAddedTransition(graph, 0, "idle", walkName, duration: 0.2f);
        (graph, var t1) = AnimGraphModel.WithAddedTransition(graph, 0, walkName, "idle", duration: 0.3f);
        Assert.Equal(0, t0);
        Assert.Equal(1, t1);
        (graph, var movedIdx) = AnimGraphModel.WithReorderedTransition(graph, 0, 1, -1);
        Assert.Equal(0, movedIdx);
        Assert.Equal(walkName, graph.Transitions[0].From);

        // Rename state updates defaultState & transitions cleanly.
        graph = AnimGraphModel.WithDefaultState(graph, 0, walkName);
        var walkState = graph.States.Single(s => s.Name == walkName);
        graph = AnimGraphModel.WithUpdatedState(graph, 0, walkName, walkState with { Name = "jog" });
        Assert.Equal("jog", graph.DefaultState);
        Assert.Equal("jog", graph.Transitions[0].From);
        Assert.Equal("jog", graph.Transitions[1].To);

        // Deleting all states preserves at least one state and fixes defaultState.
        var reduced = AnimGraphModel.WithRemovedStates(graph, 0, ["idle", "jog", blend1d, blend2d]);
        Assert.Single(reduced.States);
        Assert.Equal(reduced.States[0].Name, reduced.DefaultState);

        // Overlay layers: add, edit blendMode/weight/mask, and remove.
        (graph, var layerIdx) = AnimGraphModel.WithAddedLayer(graph, desiredName: "upper", initialClip: "icicle.animationClip:anims/wave.anim");
        Assert.Equal(1, layerIdx);
        graph = AnimGraphModel.WithUpdatedLayer(graph, layerIdx, l => l with
        {
            BlendMode = AnimationLayerBlendMode.Additive,
            Weight = 0.6f,
            Mask = new AnimationGraphMaskData(Include: ["Spine*"], Exclude: ["Head"]),
        });
        Assert.Equal(AnimationLayerBlendMode.Additive, graph.Layers[0].BlendMode);
        Assert.Equal(0.6f, graph.Layers[0].Weight);
        Assert.Equal(["Spine*"], graph.Layers[0].Mask!.Include);

        // Parameter rename propagates to BlendTrees & conditions.
        var firstFloat = graph.Parameters.First(p => p.Type == AnimationParameterType.Float);
        graph = AnimGraphModel.WithUpdatedParameter(graph, firstFloat.Name, firstFloat with { Name = "velocity" });
        Assert.Equal("velocity", graph.States.Single(s => s.Name == blend1d).Param);

        // Every mutated graph round-trips cleanly through AnimationGraphCodec.
        var roundTrip = AnimGraphModel.ParseToml(AnimGraphModel.ToToml(graph));
        Assert.True(JsonUtil.DeepEquals(AnimGraphModel.ToJson(graph), AnimGraphModel.ToJson(roundTrip)));

        // Remove overlay layer cleanly.
        graph = AnimGraphModel.WithRemovedLayer(graph, layerIdx);
        Assert.Empty(graph.Layers);
    }

    [Fact]
    public void AnimGraphModelBidirectionalTransitionCurvesSeparateAndPerLayerStorePreservesRecentAndRenames()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/a.anim");
        (graph, _) = AnimGraphModel.WithAddedState(graph, 0, "run");
        (graph, _) = AnimGraphModel.WithAddedTransition(graph, 0, "idle", "run", 0.2f);
        (graph, _) = AnimGraphModel.WithAddedTransition(graph, 0, "run", "idle", 0.2f);

        var positions = new Dictionary<string, AnimVec2>(StringComparer.Ordinal)
        {
            ["idle"] = new(0.0, 100.0),
            ["run"] = new(320.0, 100.0),
        };
        var curves = AnimGraphModel.BuildTransitionCurves(
            graph.States,
            graph.Transitions,
            id => positions[id],
            new AnimView(0.0, 0.0, 1.0));
        Assert.Equal(2, curves.Count);

        // A->B and B->A must separate vertically so they don't overlap on the same line.
        Assert.True(
            Math.Abs(curves[0].MidPoint.Y - curves[1].MidPoint.Y) >= 12.0,
            $"Bidirectional curves overlapped: mid0={curves[0].MidPoint}, mid1={curves[1].MidPoint}");

        // Hit-testing each curve selects the distinct transition index.
        Assert.Equal(0, AnimGraphModel.TransitionAt(curves, curves[0].MidPoint, 8.0));
        Assert.Equal(1, AnimGraphModel.TransitionAt(curves, curves[1].MidPoint, 8.0));

        // Per-layer layout store round-trip + asset/state/layer renames preserve Recent without corruption.
        var store = new AnimGraphStoreData(
            new Dictionary<string, Dictionary<string, Dictionary<string, AnimVec2>>>(StringComparer.Ordinal)
            {
                ["assets/hero.animgraph"] = new(StringComparer.Ordinal)
                {
                    ["base"] = new(StringComparer.Ordinal) { ["idle"] = new(12.0, 34.0), ["run"] = new(300.0, 50.0) },
                    ["upper"] = new(StringComparer.Ordinal) { ["aim"] = new(80.0, 120.0) },
                },
            },
            ["assets/other.animgraph", "assets/hero.animgraph"]);

        var toml = AnimGraphModel.EmitStore(store);
        var loaded = AnimGraphModel.ParseStore(toml);
        Assert.Equal(["assets/other.animgraph", "assets/hero.animgraph"], loaded.Recent);
        Assert.Equal(new AnimVec2(12.0, 34.0), loaded.Places["assets/hero.animgraph"]["base"]["idle"]);
        Assert.Equal(new AnimVec2(80.0, 120.0), loaded.Places["assets/hero.animgraph"]["upper"]["aim"]);

        AnimGraphModel.RenameStatePlace(loaded, "assets/hero.animgraph", "base", "idle", "stand");
        Assert.False(loaded.Places["assets/hero.animgraph"]["base"].ContainsKey("idle"));
        Assert.Equal(new AnimVec2(12.0, 34.0), loaded.Places["assets/hero.animgraph"]["base"]["stand"]);

        AnimGraphModel.RenameLayerPlaces(loaded, "assets/hero.animgraph", "upper", "arms");
        Assert.Equal(new AnimVec2(80.0, 120.0), loaded.Places["assets/hero.animgraph"]["arms"]["aim"]);

        AnimGraphModel.RenameAssetPlaces(loaded, "assets/hero.animgraph", "assets/other.animgraph");
        Assert.Equal(["assets/other.animgraph"], loaded.Recent);
        Assert.Equal(new AnimVec2(12.0, 34.0), loaded.Places["assets/other.animgraph"]["base"]["stand"]);
    }

    [Fact]
    public async Task AnimGraphPanelCommandsUndoRedoMultiLayerAndBoundaryChecks()
    {
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim"),
            });

        var expectedCommands = new[]
        {
            "animgraph.open", "animgraph.new", "animgraph.add-state", "animgraph.add-transition",
            "animgraph.delete", "animgraph.move-node", "animgraph.set-default-state", "animgraph.frame-all",
        };
        foreach (var id in expectedCommands)
            Assert.NotNull(harness.Registry.Get(id));

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);

        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:idle") is not null);
        harness.PumpFrames(2);
        Assert.Equal("anims/hero.animgraph", harness.Panel.State().Path);

        // Add Clip, 1D BlendTree, and 2D BlendTree states.
        Assert.True((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" })).Ok);
        Assert.True((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "loco1d", ["kind"] = "1d" })).Ok);
        Assert.True((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "strafe2d", ["kind"] = "2d" })).Ok);
        harness.PumpFrames(2);
        Assert.NotNull(harness.Tree.FindKey("node:run"));
        Assert.NotNull(harness.Tree.FindKey("node:loco1d"));
        Assert.NotNull(harness.Tree.FindKey("node:strafe2d"));

        // Add transitions & set default state.
        Assert.True((await harness.Registry.RunAsync("animgraph.add-transition", new JsonObject
        {
            ["from"] = "idle",
            ["to"] = "run",
            ["duration"] = 0.25,
            ["exitTime"] = 0.85,
        })).Ok);
        Assert.True((await harness.Registry.RunAsync("animgraph.set-default-state", new JsonObject { ["state"] = "run" })).Ok);
        harness.PumpFrames(2);
        Assert.Equal("run", harness.Graph("anims/hero.animgraph").DefaultState);
        Assert.Single(harness.Graph("anims/hero.animgraph").Transitions);

        // Move node & verify persisted anim-graph.toml layout store.
        Assert.True((await harness.Registry.RunAsync("animgraph.move-node", new JsonObject
        {
            ["state"] = "run",
            ["x"] = 410,
            ["y"] = 180,
        })).Ok);
        harness.PumpFrames(2);
        Assert.Equal(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("run"));
        var persisted = AnimGraphModel.ParseStore(harness.Store.Text);
        Assert.Equal(new AnimVec2(410.0, 180.0), persisted.Places["anims/hero.animgraph"]["base"]["run"]);

        // Frame all command passes boundary checks.
        Assert.True((await harness.Registry.RunAsync("animgraph.frame-all")).Ok);
        harness.PumpFrames(2);

        // Undo & Redo state default change and node move.
        Assert.True(harness.Main.Undo.CanUndo);
        await harness.Main.Undo.UndoAsync();
        harness.PumpFrames(2);
        Assert.NotEqual(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("run"));
        await harness.Main.Undo.RedoAsync();
        harness.PumpFrames(2);
        Assert.Equal(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("run"));

        // Delete transition and state.
        Assert.True((await harness.Registry.RunAsync("animgraph.delete", new JsonObject { ["transition"] = 0 })).Ok);
        Assert.Empty(harness.Graph("anims/hero.animgraph").Transitions);
        Assert.True((await harness.Registry.RunAsync("animgraph.delete", new JsonObject { ["states"] = new JsonArray("strafe2d") })).Ok);
        harness.PumpFrames(2);
        Assert.Null(harness.Tree.FindKey("node:strafe2d"));

        // Add overlay layer via tab bar button, verify switch and removal.
        var addLayerBtn = harness.Tree.FindKey("animgraph-add-layer");
        Assert.NotNull(addLayerBtn);
        addLayerBtn!.Node.OnClick?.Invoke(default!);
        await harness.WaitUntilAsync(() => harness.Panel.ActiveLayer == 1 && harness.Graph("anims/hero.animgraph").Layers.Count == 1);
        harness.PumpFrames(2);
        Assert.NotNull(harness.Tree.FindKey("animgraph-remove-layer"));
        harness.Tree.FindKey("animgraph-remove-layer")!.Node.OnClick?.Invoke(default!);
        await harness.WaitUntilAsync(() => harness.Panel.ActiveLayer == 0 && harness.Graph("anims/hero.animgraph").Layers.Count == 0);
        harness.PumpFrames(2);

        // Create a brand new graph via animgraph.new.
        Assert.True((await harness.Registry.RunAsync("animgraph.new", new JsonObject { ["path"] = "anims/new_graph.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Panel.State().Path == "anims/new_graph.animgraph");
        harness.PumpFrames(2);
        Assert.True(harness.HasGraph("anims/new_graph.animgraph"));
    }

    [Fact]
    public async Task AnimGraphPanelSelectionSyncAutoLinksControllerAndPreservesManualOpen()
    {
        var hero = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        var other = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/walk.anim");
        (other, _) = AnimGraphModel.WithAddedState(other, 0, "sprint");

        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = hero,
                ["anims/other.animgraph"] = other,
            },
            entityControllers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["hero"] = "icicle.animationGraph:anims/hero.animgraph",
            });

        await harness.Panel.OpenedAsync();
        harness.Selection.Set(SelectionOps.Of(["hero"], "hero", StringComparer.Ordinal));
        await harness.WaitUntilAsync(() => harness.Panel.State().Path == "anims/hero.animgraph" && harness.Tree.FindKey("node:idle") is not null);
        harness.PumpFrames(2);

        // Selecting an unrelated entity keeps the currently open graph intact.
        harness.Selection.Set(SelectionOps.Of(["crate"], "crate", StringComparer.Ordinal));
        harness.PumpFrames(3);
        Assert.Equal("anims/hero.animgraph", harness.Panel.State().Path);

        // Manually opening another graph switches to manual mode; selecting hero again does NOT clobber it.
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/other.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Panel.State().Path == "anims/other.animgraph" && harness.Tree.FindKey("node:sprint") is not null);
        harness.Selection.Set(SelectionOps.Of(["hero"], "hero", StringComparer.Ordinal));
        harness.PumpFrames(3);
        Assert.Equal("anims/other.animgraph", harness.Panel.State().Path);
    }

    [Fact]
    public async Task AnimGraphPanelPlayModePollsControllerStateHighlightsActiveAndTransitionAndSetsParams()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedState(graph, 0, "run");
        (graph, _) = AnimGraphModel.WithAddedParameter(graph, "speed", AnimationParameterType.Float, 0.2f);
        (graph, _) = AnimGraphModel.WithAddedParameter(graph, "aiming", AnimationParameterType.Bool, 0f);
        (graph, _) = AnimGraphModel.WithAddedParameter(graph, "jump", AnimationParameterType.Trigger, 0f);
        (graph, _) = AnimGraphModel.WithAddedTransition(graph, 0, "idle", "run", 0.25f);

        var playing = false;
        var nowMs = 0.0;
        var setParamCalls = new List<(string Name, JsonNode? Value)>();
        var runtimeState = new JsonObject
        {
            ["entity"] = "hero",
            ["graph"] = "icicle.animationGraph:anims/hero.animgraph",
            ["ready"] = true,
            ["enabled"] = true,
            ["state"] = "idle",
            ["stateIndex"] = 0,
            ["stateTime"] = 0.4,
            ["nextState"] = "run",
            ["nextStateIndex"] = 1,
            ["transitioning"] = true,
            ["transitionTime"] = 0.15,
            ["transitionDuration"] = 0.25,
            ["transitionProgress"] = 0.6,
            ["parameters"] = new JsonObject
            {
                ["speed"] = 0.75,
                ["aiming"] = 1.0,
                ["jump"] = 0.0,
            },
        };

        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            },
            entityControllers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["hero"] = "icicle.animationGraph:anims/hero.animgraph",
            },
            isPlaying: () => playing,
            now: () => nowMs,
            onRpc: (method, p) =>
            {
                if (method == "animation.controller_state")
                    return (true, runtimeState.DeepClone());
                if (method == "animation.controller_set_param")
                {
                    setParamCalls.Add((p!["name"]!.GetValue<string>(), p["value"]?.DeepClone()));
                    return (true, new JsonObject { ["ok"] = true });
                }
                return (false, null);
            });

        await harness.Panel.OpenedAsync();
        harness.Selection.Set(SelectionOps.Of(["hero"], "hero", StringComparer.Ordinal));
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:run") is not null);
        harness.PumpFrames(2);

        // Enter Play Mode -> polls animation.controller_state and renders transition progress bar & live trigger.
        playing = true;
        nowMs = 100.0;
        await harness.WaitUntilAsync(() =>
        {
            nowMs += 100.0;
            return harness.Tree.FindKey("progress:run") is not null && harness.Tree.FindKey("trigger:jump") is not null;
        });
        harness.PumpFrames(2);

        // Clicking live Trigger button dispatches animation.controller_set_param.
        harness.Tree.FindKey("trigger:jump")!.Node.OnClick?.Invoke(default!);
        await harness.WaitUntilAsync(() => setParamCalls.Count >= 1);
        Assert.Equal("jump", setParamCalls[0].Name);

        // Updating runtime state invalidates BuildBoundary cleanly without staleness.
        runtimeState["state"] = "run";
        runtimeState["transitioning"] = false;
        runtimeState["nextState"] = null;
        runtimeState["transitionProgress"] = 0.0;
        nowMs += 200.0;
        await harness.WaitUntilAsync(() =>
        {
            nowMs += 100.0;
            return harness.Tree.FindKey("progress:run") is null;
        });
        harness.PumpFrames(2);

        // Exit Play Mode cleanly.
        playing = false;
        nowMs += 200.0;
        harness.PumpFrames(2);
        Assert.Null(harness.Tree.FindKey("trigger:jump"));
    }

    [Fact]
    public async Task AnimGraphPanelStateAndLayerRenamePreservesPlacesSelectionAndUndoRedo()
    {
        static UiTextInput FindFieldInput(UiTree tree, string fieldKey)
        {
            var row = tree.FindKey(fieldKey);
            Assert.NotNull(row);
            static UiTextInput? Walk(UiNode n)
            {
                if (n.TextInput is { } ti) return ti;
                if (n.Children is not null)
                {
                    foreach (var c in n.Children)
                    {
                        if (Walk(c) is { } found) return found;
                    }
                }
                return null;
            }
            var input = Walk(row!.Node);
            Assert.NotNull(input);
            return input!;
        }

        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim"),
            });

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:idle") is not null);

        // Add state "run" (auto-selected) and move it to a custom canvas position.
        Assert.True((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" })).Ok);
        Assert.True((await harness.Registry.RunAsync("animgraph.move-node", new JsonObject
        {
            ["state"] = "run",
            ["x"] = 410,
            ["y"] = 180,
        })).Ok);
        harness.PumpFrames(2);
        Assert.Equal(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("run"));

        // Preview-phase (Drag) edits on state name must NOT mutate the document, clear selection, or unmount the textbox!
        await harness.Panel.EditStateNameAsync(0, "base", "run", new FieldEdit<string>(FieldPhase.Drag, _ => "s"));
        harness.PumpFrames(2);
        Assert.Contains(harness.Graph("anims/hero.animgraph").States, s => s.Name == "run");
        Assert.NotNull(harness.Tree.FindKey("ag/state/0/run/name"));
        await harness.Panel.EditStateNameAsync(0, "base", "run", new FieldEdit<string>(FieldPhase.Cancel, static s => s));
        harness.PumpFrames(2);

        // Rename "run" -> "sprint" via the sidebar state name text input.
        var stateInput = FindFieldInput(harness.Tree, "ag/state/0/run/name");
        stateInput.OnSubmit!.Invoke("sprint");
        await harness.WaitUntilAsync(() => harness.Graph("anims/hero.animgraph").States.Any(s => s.Name == "sprint"));
        harness.PumpFrames(2);

        // Renamed state must keep its canvas position, stay selected, and update the persisted store.
        Assert.Equal(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("sprint"));
        Assert.NotNull(harness.Tree.FindKey("ag/state/0/sprint/name"));
        var storeAfterRename = AnimGraphModel.ParseStore(harness.Store.Text);
        Assert.Equal(new AnimVec2(410.0, 180.0), storeAfterRename.Places["anims/hero.animgraph"]["base"]["sprint"]);
        Assert.False(storeAfterRename.Places["anims/hero.animgraph"]["base"].ContainsKey("run"));

        // Undo must restore both state name and its moved canvas position & selection!
        await harness.Main.Undo.UndoAsync();
        harness.PumpFrames(2);
        Assert.Contains(harness.Graph("anims/hero.animgraph").States, s => s.Name == "run");
        Assert.Equal(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("run"));
        Assert.NotNull(harness.Tree.FindKey("ag/state/0/run/name"));
        var storeAfterUndo = AnimGraphModel.ParseStore(harness.Store.Text);
        Assert.Equal(new AnimVec2(410.0, 180.0), storeAfterUndo.Places["anims/hero.animgraph"]["base"]["run"]);
        Assert.False(storeAfterUndo.Places["anims/hero.animgraph"]["base"].ContainsKey("sprint"));

        // Redo must re-apply both state name and its moved canvas position & selection!
        await harness.Main.Undo.RedoAsync();
        harness.PumpFrames(2);
        Assert.Contains(harness.Graph("anims/hero.animgraph").States, s => s.Name == "sprint");
        Assert.Equal(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("sprint"));
        Assert.NotNull(harness.Tree.FindKey("ag/state/0/sprint/name"));

        // Add an overlay layer, move its state, rename the layer, and verify Undo/Redo restores layer places!
        harness.Tree.FindKey("animgraph-add-layer")!.Node.OnClick?.Invoke(default!);
        await harness.WaitUntilAsync(() => harness.Panel.ActiveLayer == 1 && harness.Graph("anims/hero.animgraph").Layers.Count == 1);
        harness.PumpFrames(2);

        var origLayerName = harness.Graph("anims/hero.animgraph").Layers[0].Name;
        var layerState = harness.Graph("anims/hero.animgraph").Layers[0].States[0].Name;
        Assert.True((await harness.Registry.RunAsync("animgraph.move-node", new JsonObject
        {
            ["state"] = layerState,
            ["x"] = 520,
            ["y"] = 260,
            ["layer"] = 1,
        })).Ok);
        harness.PumpFrames(2);
        Assert.Equal(new AnimVec2(520.0, 260.0), harness.Panel.GetNodePosition(layerState));

        var layerInput = FindFieldInput(harness.Tree, "ag/layer/1/name");
        layerInput.OnSubmit!.Invoke("upper_body");
        await harness.WaitUntilAsync(() => harness.Graph("anims/hero.animgraph").Layers[0].Name == "upper_body");
        harness.PumpFrames(2);
        Assert.Equal(new AnimVec2(520.0, 260.0), harness.Panel.GetNodePosition(layerState));

        await harness.Main.Undo.UndoAsync();
        harness.PumpFrames(2);
        Assert.Equal(origLayerName, harness.Graph("anims/hero.animgraph").Layers[0].Name);
        Assert.Equal(new AnimVec2(520.0, 260.0), harness.Panel.GetNodePosition(layerState));
        var storeAfterLayerUndo = AnimGraphModel.ParseStore(harness.Store.Text);
        Assert.Equal(new AnimVec2(520.0, 260.0), storeAfterLayerUndo.Places["anims/hero.animgraph"][origLayerName][layerState]);

        await harness.Main.Undo.RedoAsync();
        harness.PumpFrames(2);
        Assert.Equal("upper_body", harness.Graph("anims/hero.animgraph").Layers[0].Name);
        Assert.Equal(new AnimVec2(520.0, 260.0), harness.Panel.GetNodePosition(layerState));
    }

    [Fact]
    public async Task AnimGraphPanelPlayModeParsesIntegerEntityIdFromControllerState()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedState(graph, 0, "run");
        (graph, _) = AnimGraphModel.WithAddedTransition(graph, 0, "idle", "run", 0.25f);

        var playing = true;
        var nowMs = 0.0;
        var runtimeState = new JsonObject
        {
            ["entity"] = 4294967297UL,
            ["graph"] = "icicle.animationGraph:anims/hero.animgraph",
            ["ready"] = true,
            ["enabled"] = true,
            ["state"] = "idle",
            ["stateIndex"] = 0,
            ["stateTime"] = 0.4,
            ["nextState"] = "run",
            ["nextStateIndex"] = 1,
            ["transitioning"] = true,
            ["transitionTime"] = 0.15,
            ["transitionDuration"] = 0.25,
            ["transitionProgress"] = 0.6,
            ["parameters"] = new JsonObject(),
        };

        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            },
            entityControllers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["hero"] = "icicle.animationGraph:anims/hero.animgraph",
            },
            isPlaying: () => playing,
            now: () => nowMs,
            onRpc: (method, _) => method == "animation.controller_state"
                ? (true, runtimeState.DeepClone())
                : (false, null));

        await harness.Panel.OpenedAsync();
        harness.Selection.Set(SelectionOps.Of(["hero"], "hero", StringComparer.Ordinal));
        await harness.WaitUntilAsync(() =>
        {
            nowMs += 100.0;
            return harness.Tree.FindKey("progress:run") is not null;
        });
        harness.PumpFrames(2);

        // Changing only the integer entity ID in animation.controller_state must be parsed and bump panel Version.
        var versionBefore = harness.Panel.Version;
        runtimeState["entity"] = 4294967298UL;
        await harness.WaitUntilAsync(() =>
        {
            nowMs += 100.0;
            return harness.Panel.Version > versionBefore;
        });
        harness.PumpFrames(2);
    }

    private sealed class AnimGraphHarness
    {
        public required AppSession Main { get; init; }
        public required SelectionModel Selection { get; init; }
        public required EditorCommandRegistry Registry { get; init; }
        public required AnimGraphPanel Panel { get; init; }
        public required UiTree Tree { get; init; }
        public required MemoryAnimLayoutStore Store { get; init; }
        public required Dictionary<string, JsonObject> Docs { get; init; }

        public AnimationGraphData Graph(string path) => AnimGraphModel.FromJson(Docs[path], path);
        public bool HasGraph(string path) => Docs.ContainsKey(path);

        public void PumpFrames(int count)
        {
            for (var i = 0; i < count; i++)
            {
                Panel.Frame();
                Tree.Invalidate();
                Tree.Build();
                Tree.Layout();
            }
        }

        public async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                PumpFrames(1);
                if (predicate()) return;
                await Task.Delay(10);
            }
            PumpFrames(1);
            Assert.True(predicate(), "Timed out waiting for AnimGraphPanel condition.");
        }
    }

    private sealed class MemoryAnimLayoutStore : ILayoutStore
    {
        public string? Text { get; private set; }
        public Task<string?> ReadAsync() => Task.FromResult(Text);
        public Task WriteAsync(string content)
        {
            Text = content;
            return Task.CompletedTask;
        }
    }

    private sealed class AnimStubCatalogue : IAssetCatalogue
    {
        private readonly Dictionary<string, string> _kindByPath = new(StringComparer.Ordinal);
        private readonly List<Action> _listeners = [];

        public void Add(string path, string kind)
        {
            _kindByPath[path] = kind;
            foreach (var fn in _listeners.ToArray()) fn();
        }

        public Task PullAsync() => Task.CompletedTask;
        public string NameOf(string path) => Paths.BaseName(path);
        public string? IdOf(string path) => null;
        public (string Stem, string Extension) Split(string path)
        {
            var dot = path.LastIndexOf('.');
            return dot <= 0 ? (path, string.Empty) : (path[..dot], path[dot..]);
        }
        public string? PathOf(string assetRef)
        {
            var colon = assetRef.IndexOf(':', StringComparison.Ordinal);
            return colon >= 0 ? assetRef[(colon + 1)..] : assetRef;
        }
        public string? RefOf(string kind, string path) => $"{kind}:{path}";
        public ShownAsset Shown(string reference) => new(Paths.BaseName(PathOf(reference) ?? reference));
        public AssetEntrySummary? AssetOf(string path) =>
            _kindByPath.TryGetValue(path, out var kind) ? new AssetEntrySummary(path, kind) : null;
        public AssetKindLook LookOf(string kind, DesignTokens? tokens = null) =>
            new(IconName.Animation, tokens?.Color.AssetType.Animation ?? UiColor.White, kind == AnimGraphModel.GraphKind ? "Animation Graph" : "Animation Clip");
        public IReadOnlyList<QuickPickItem<JsonObject>> Items(string kind) =>
            _kindByPath
                .Where(kv => string.Equals(kv.Value, kind, StringComparison.Ordinal))
                .Select(kv => new QuickPickItem<JsonObject>(
                    kv.Key,
                    new JsonObject { ["path"] = kv.Key, ["ref"] = $"{kv.Value}:{kv.Key}" },
                    _ => NameOf(kv.Key)))
                .ToArray();
        public void OnChanged(Action listener) => _listeners.Add(listener);
    }

    private sealed class AnimStubMenuController : IMenuController
    {
        public string? Popup => null;
        public void Open(MenuSpec spec) { }
        public void Close() { }
        public void Context(IReadOnlyList<MenuEntry> entries, double x, double y, bool keyboard = false) { }
        public MenuButtonHandlers Button(Func<IReadOnlyList<MenuEntry>> entries) =>
            new(_ => { }, _ => { }, _ => { }, _ => { });
        public void Frame() { }
        public IReadOnlyList<UiNode> Nodes(BuildContext ctx) => [];
    }

    private sealed class AnimTestServices(ISelectionStore selection, AppSession main) : IEditorServices
    {
        public ISelectionStore Selection { get; } = selection;
        public string World => "default";
        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            main.CallAsync(method, parameters);
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec) =>
            Task.FromResult<(bool, T?)>((false, default));
        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);
        public void Status(Func<MessageCatalog, string> receipt) { }
        public void Toast(EditorToast toast) { }
    }

    private static AnimGraphHarness CreateHarness(
        Dictionary<string, AnimationGraphData> initialGraphs,
        Dictionary<string, string>? entityControllers = null,
        Func<bool>? isPlaying = null,
        Func<double>? now = null,
        Func<string, JsonObject?, (bool Handled, JsonNode? Result)>? onRpc = null)
    {
        var docs = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var generations = new Dictionary<string, long>(StringComparer.Ordinal);
        var assets = new AnimStubCatalogue();
        assets.Add("anims/idle.anim", AnimGraphModel.ClipKind);
        assets.Add("anims/walk.anim", AnimGraphModel.ClipKind);
        foreach (var (path, data) in initialGraphs)
        {
            docs[path] = AnimGraphModel.ToJson(data);
            generations[path] = 1L;
            assets.Add(path, AnimGraphModel.GraphKind);
        }

        var controllers = entityControllers ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var selection = new SelectionModel();
        Task<JsonNode?> HandleRpc(string method, JsonObject? p)
        {
            if (onRpc is not null)
            {
                var (handled, res) = onRpc(method, p);
                if (handled) return Task.FromResult(res);
            }

            switch (method)
            {
                case "asset.load":
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "asset.info":
                {
                    var r = p?["ref"]?.GetValue<string>() ?? string.Empty;
                    var path = assets.PathOf(r) ?? r;
                    if (docs.TryGetValue(path, out var d))
                    {
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["ref"] = $"{AnimGraphModel.GraphKind}:{path}",
                            ["state"] = "ready",
                            ["pending"] = false,
                            ["generation"] = generations.GetValueOrDefault(path, 1L),
                            ["details"] = d.DeepClone(),
                        });
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["state"] = "missing", ["error"] = "missing" });
                }
                case "asset.read":
                {
                    var path = p?["path"]?.GetValue<string>() ?? string.Empty;
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["json"] = docs.TryGetValue(path, out var d) ? d.DeepClone() : new JsonObject(),
                    });
                }
                case "asset.write":
                {
                    var path = p!["path"]!.GetValue<string>();
                    docs[path] = (JsonObject)p["json"]!.DeepClone();
                    var gen = generations.GetValueOrDefault(path, 0L) + 1L;
                    generations[path] = gen;
                    if (assets.AssetOf(path) is null)
                        assets.Add(path, AnimGraphModel.GraphKind);
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["reloaded"] = new JsonArray(
                            new JsonObject { ["ref"] = $"{AnimGraphModel.GraphKind}:{path}", ["generation"] = gen }),
                    });
                }
                case "world.get_components":
                {
                    var entity = p?["entity"]?.GetValue<string>() ?? string.Empty;
                    var comps = new JsonObject();
                    if (controllers.TryGetValue(entity, out var graphRef))
                    {
                        comps["icicle.AnimationController"] = new JsonObject
                        {
                            ["graph"] = graphRef,
                            ["enabled"] = true,
                        };
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["components"] = comps });
                }
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        }

        ProtocolSend Connect(string _) => async (raw, _) =>
        {
            var req = JsonNode.Parse(raw)!.AsObject();
            var reqId = req["id"]!.DeepClone();
            var method = req["method"]!.GetValue<string>();
            var parameters = req["params"] as JsonObject;
            var result = await HandleRpc(method, parameters);
            return (string?)new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["result"] = result ?? new JsonObject(),
            }.ToJsonString();
        };
        var main = new AppSession(new AppSessionOptions("main", Connect, selection, now ?? (() => 0.0)));

        var store = new MemoryAnimLayoutStore();
        var services = new AnimTestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        registry.Register(new EditorCommand(
            "panel.focus.anim-graph",
            static m => m.Get(I18nKeys.PanelsAnimGraph),
            static (_, _) => Task.FromResult<JsonNode?>(null)));

        UiSurface? surface = null;
        AnimGraphPanel? panel = null;
        var fields = new EditorFields(new FieldsOptions(() => panel?.Invalidate(), () => surface));
        panel = new AnimGraphPanel(new AnimGraphOptions(
            Main: main,
            Assets: assets,
            Fields: fields,
            Menus: new AnimStubMenuController(),
            Surface: () => surface,
            Run: (id, src) => { _ = registry.RunAsync(id, null, src, interactive: true); },
            Status: fn => services.Status(fn),
            Toast: t => services.Toast(t),
            Rebuild: () => { },
            Now: now ?? (() => 0.0),
            Store: store,
            Selection: () => selection.Current,
            Playing: isPlaying,
            Game: main));
        panel.Register(registry);

        var tokens = DesignTokens.Resolve(UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!);
        var tree = new UiTree(ui =>
        {
            var ctx = new BuildContext(
                tokens,
                MessageCatalog.EnUs,
                id =>
                {
                    var cmd = registry.Get(id);
                    var c = registry.CreateContext(CommandSource.Button, interactive: false);
                    var reason = cmd?.Enabled?.Invoke(c)?.Invoke(MessageCatalog.EnUs);
                    return new UiTooltip(cmd?.Title(MessageCatalog.EnUs) ?? id, Reason: reason);
                },
                Ui: ui);
            return ui.Memo("panel:anim-graph", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 1024, height: 520);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        return new AnimGraphHarness
        {
            Main = main,
            Selection = selection,
            Registry = registry,
            Panel = panel,
            Tree = tree,
            Store = store,
            Docs = docs,
        };
    }
}
