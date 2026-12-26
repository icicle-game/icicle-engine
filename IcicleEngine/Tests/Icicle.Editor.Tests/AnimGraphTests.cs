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
    public void AnimGraphModelBidirectionalTransitionCurvesSeparateAndPerLayerLayoutRoundTripsAndRenames()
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

        // One asset's per-layer layout round-trips through its stored table, and state/layer renames move places.
        var layout = new AnimGraphLayout();
        layout.Places["base"] = new(StringComparer.Ordinal) { ["idle"] = new(12.0, 34.0), ["run"] = new(300.0, 50.0) };
        layout.Places["upper"] = new(StringComparer.Ordinal) { ["aim"] = new(80.0, 120.0) };
        layout.Places["empty"] = new(StringComparer.Ordinal);
        layout.Views["base"] = new AnimView(1.0, 2.0, 1.5);

        var table = AnimGraphModel.WriteLayout(layout);
        Assert.Equal(["base", "upper"], table.Select(static kv => kv.Key));
        var loaded = AnimGraphModel.ReadLayout(TomlCodec.Parse(TomlCodec.Emit(new JsonObject { ["assets/hero.animgraph"] = table }))["assets/hero.animgraph"] as JsonObject);
        Assert.Equal(new AnimVec2(12.0, 34.0), loaded.Places["base"]["idle"]);
        Assert.Equal(new AnimVec2(80.0, 120.0), loaded.Places["upper"]["aim"]);
        Assert.Empty(loaded.Views);

        AnimGraphModel.RenameStatePlace(loaded, "base", "idle", "stand");
        Assert.False(loaded.Places["base"].ContainsKey("idle"));
        Assert.Equal(new AnimVec2(12.0, 34.0), loaded.Places["base"]["stand"]);

        AnimGraphModel.RenameLayerPlaces(loaded, "upper", "arms");
        Assert.Equal(new AnimVec2(80.0, 120.0), loaded.Places["arms"]["aim"]);
        Assert.False(loaded.Places.ContainsKey("upper"));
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
        var persisted = harness.Store.Text;
        Assert.Equal(new AnimVec2(410.0, 180.0), StoredLayout(persisted, "anims/hero.animgraph").Places["base"]["run"]);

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
    public async Task ANewGraphWhoseNameIsTakenGetsTheNextFreeNameAndLeavesTheOthers()
    {
        var (hero, _) = AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim"), 0, "sprint");
        var harness = CreateHarness(new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal) { ["anims/hero.animgraph"] = hero });
        var before = harness.Docs["anims/hero.animgraph"].ToJsonString();

        var second = await harness.Registry.RunAsync("animgraph.new", new JsonObject { ["path"] = "anims/hero.animgraph" });
        var third = await harness.Registry.RunAsync("animgraph.new", new JsonObject { ["path"] = "anims/hero" });

        Assert.Equal("anims/hero-2.animgraph", second.Result!["path"]!.GetValue<string>());
        Assert.Equal("anims/hero-3.animgraph", third.Result!["path"]!.GetValue<string>());
        Assert.Equal(before, harness.Docs["anims/hero.animgraph"].ToJsonString());
    }

    [Fact]
    public async Task AnimGraphPanelFollowsTheGraphOfTheActiveEntitysController()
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

        // With another graph open by hand, the toolbar offers the selected entity's graph.
        harness.Selection.Set(SelectionOps.Of(["crate"], "crate", StringComparer.Ordinal));
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/other.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Panel.State().Path == "anims/other.animgraph" && harness.Tree.FindKey("node:sprint") is not null);
        harness.Selection.Set(SelectionOps.Of(["hero"], "hero", StringComparer.Ordinal));
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("entity-graph") is not null);
        Assert.Equal("anims/other.animgraph", harness.Panel.State().Path);
    }

    [Fact]
    public async Task OpeningAProjectClosesTheGraphAndDropsTheSelectionAndTheActiveLayer()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedLayer(graph, desiredName: "upper", initialClip: "icicle.animationClip:anims/wave.anim");
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            });
        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:idle") is not null);
        Assert.True((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip", ["layer"] = 1 })).Ok);
        var before = harness.Panel.State();
        Assert.Equal(1, before.ActiveLayer);
        Assert.Equal("run", Assert.Single(before.States));

        await harness.Panel.OpenedAsync();
        var after = harness.Panel.State();
        Assert.Null(after.Path);
        Assert.Equal(0, after.ActiveLayer);
        Assert.Empty(after.States);
        Assert.Equal(-1, after.SelectedTransition);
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
        nowMs = 100.0;
        await harness.Play.ToggleAsync(nowMs);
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
        nowMs += 200.0;
        await harness.Play.ToggleAsync(nowMs);
        harness.PumpFrames(2);
        Assert.Null(harness.Tree.FindKey("trigger:jump"));
    }

    [Fact]
    public async Task AnimGraphPanelStateAndLayerRenamePreservesPlacesSelectionAndUndoRedo()
    {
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
        harness.Type("ag/state/0/run/name", "sprint");
        harness.Key("Enter");
        await harness.WaitUntilAsync(() => harness.Graph("anims/hero.animgraph").States.Any(s => s.Name == "sprint"));
        harness.PumpFrames(2);

        // Renamed state must keep its canvas position, stay selected, and update the persisted store.
        Assert.Equal(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("sprint"));
        Assert.NotNull(harness.Tree.FindKey("ag/state/0/sprint/name"));
        var storeAfterRename = harness.Store.Text;
        Assert.Equal(new AnimVec2(410.0, 180.0), StoredLayout(storeAfterRename, "anims/hero.animgraph").Places["base"]["sprint"]);
        Assert.False(StoredLayout(storeAfterRename, "anims/hero.animgraph").Places["base"].ContainsKey("run"));

        // Undo must restore both state name and its moved canvas position & selection!
        await harness.Main.Undo.UndoAsync();
        harness.PumpFrames(2);
        Assert.Contains(harness.Graph("anims/hero.animgraph").States, s => s.Name == "run");
        Assert.Equal(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("run"));
        Assert.NotNull(harness.Tree.FindKey("ag/state/0/run/name"));
        var storeAfterUndo = harness.Store.Text;
        Assert.Equal(new AnimVec2(410.0, 180.0), StoredLayout(storeAfterUndo, "anims/hero.animgraph").Places["base"]["run"]);
        Assert.False(StoredLayout(storeAfterUndo, "anims/hero.animgraph").Places["base"].ContainsKey("sprint"));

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

        harness.Type("ag/layer/1/name", "upper_body");
        harness.Key("Tab");
        await harness.WaitUntilAsync(() => harness.Graph("anims/hero.animgraph").Layers[0].Name == "upper_body");
        harness.PumpFrames(2);
        Assert.Equal(new AnimVec2(520.0, 260.0), harness.Panel.GetNodePosition(layerState));

        await harness.Main.Undo.UndoAsync();
        harness.PumpFrames(2);
        Assert.Equal(origLayerName, harness.Graph("anims/hero.animgraph").Layers[0].Name);
        Assert.Equal(new AnimVec2(520.0, 260.0), harness.Panel.GetNodePosition(layerState));
        var storeAfterLayerUndo = harness.Store.Text;
        Assert.Equal(new AnimVec2(520.0, 260.0), StoredLayout(storeAfterLayerUndo, "anims/hero.animgraph").Places[origLayerName][layerState]);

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
            now: () => nowMs,
            onRpc: (method, _) => method == "animation.controller_state"
                ? (true, runtimeState.DeepClone())
                : (false, null));
        await harness.Play.ToggleAsync();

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

    [Fact]
    public async Task AnimGraphPanelCommitFailureDoesNotMutatePlacesOrPushOrphanUndo()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedState(graph, 0, "run");

        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            });

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:run") is not null);

        Assert.True((await harness.Registry.RunAsync("animgraph.move-node", new JsonObject
        {
            ["state"] = "run",
            ["x"] = 320,
            ["y"] = 140,
        })).Ok);
        harness.PumpFrames(2);

        var undoDepthBefore = harness.Main.Undo.Position;

        // Externally modify the document on disk so AssetDocument.CommitAsync fails with Conflict.
        var externallyChanged = AnimGraphModel.WithAddedState(graph, 0, "external").Graph;
        harness.Docs["anims/hero.animgraph"] = AnimGraphModel.ToJson(externallyChanged);

        // Attempt to rename "run" -> "sprint": commit fails due to conflict.
        await harness.Panel.EditStateNameAsync(0, "base", "run", new FieldEdit<string>(FieldPhase.Set, _ => "sprint"));
        harness.PumpFrames(2);

        // Places must still be under "run" (NOT renamed to "sprint"), and NO orphan Undo entry pushed.
        var store = harness.Store.Text;
        Assert.True(StoredLayout(store, "anims/hero.animgraph").Places["base"].ContainsKey("run"));
        Assert.False(StoredLayout(store, "anims/hero.animgraph").Places["base"].ContainsKey("sprint"));
        Assert.Equal(undoDepthBefore, harness.Main.Undo.Position);
    }

    [Fact]
    public async Task AnimGraphPanelSwitchingGraphMidCommitDoesNotCrossContaminateOtherGraph()
    {
        var graphA = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graphA, _) = AnimGraphModel.WithAddedState(graphA, 0, "run");
        var graphB = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graphB, _) = AnimGraphModel.WithAddedState(graphB, 0, "jump");

        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptWrite = false;

        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/a.animgraph"] = graphA,
                ["anims/b.animgraph"] = graphB,
            },
            onRpcAsync: async (method, p, next) =>
            {
                if (interceptWrite && method == "asset.write" && p?["path"]?.GetValue<string>() == "anims/a.animgraph")
                {
                    writeStarted.TrySetResult();
                    await releaseWrite.Task;
                }
                return await next();
            });

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/a.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:run") is not null);
        Assert.True((await harness.Registry.RunAsync("animgraph.move-node", new JsonObject
        {
            ["state"] = "run",
            ["x"] = 450,
            ["y"] = 210,
        })).Ok);
        harness.PumpFrames(2);

        // Start renaming "run" -> "sprint" on graph A, and pause mid-write.
        interceptWrite = true;
        var renameTask = harness.Panel.EditStateNameAsync(0, "base", "run", new FieldEdit<string>(FieldPhase.Set, _ => "sprint"));
        await writeStarted.Task;

        // While graph A's write is in flight, switch to graph B and select "jump".
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/b.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:jump") is not null);
        Assert.True((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "dash", ["kind"] = "clip" })).Ok);
        harness.PumpFrames(2);
        Assert.Equal("dash", harness.Panel.Selection.Active);

        // Release graph A's rename commit.
        releaseWrite.SetResult();
        await renameTask;
        harness.PumpFrames(2);

        // Graph B's selection ("dash") and places must remain untouched; Graph A's places moved to "sprint".
        Assert.Equal("dash", harness.Panel.Selection.Active);
        var store = harness.Store.Text;
        Assert.Equal(new AnimVec2(450.0, 210.0), StoredLayout(store, "anims/a.animgraph").Places["base"]["sprint"]);
        Assert.False(StoredLayout(store, "anims/b.animgraph").Places.TryGetValue("base", out var bStates) &&
                     bStates.ContainsKey("sprint"));
    }

    [Fact]
    public async Task AnimGraphPanelRenameUndoRedoPreservesSelectionWhenRebuildRunsSynchronously()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedState(graph, 0, "run");

        AnimGraphHarness? harness = null;
        var rebuilding = false;
        harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            },
            onRebuild: () =>
            {
                if (harness is null || rebuilding) return;
                rebuilding = true;
                try
                {
                    harness.Tree.Invalidate();
                    harness.Tree.Build();
                }
                finally
                {
                    rebuilding = false;
                }
            });

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:run") is not null);
        Assert.True((await harness.Registry.RunAsync("animgraph.move-node", new JsonObject
        {
            ["state"] = "run",
            ["x"] = 390,
            ["y"] = 170,
        })).Ok);
        harness.PumpFrames(2);

        await harness.Panel.EditStateNameAsync(0, "base", "run", new FieldEdit<string>(FieldPhase.Set, _ => "sprint"));
        harness.PumpFrames(2);
        Assert.Equal("sprint", harness.Panel.Selection.Active);
        Assert.Equal(new AnimVec2(390.0, 170.0), harness.Panel.GetNodePosition("sprint"));

        // Undo must NOT wipe selection even when Rebuild builds synchronously during undo!
        await harness.Main.Undo.UndoAsync();
        harness.PumpFrames(2);
        Assert.Equal("run", harness.Panel.Selection.Active);
        Assert.Equal(new AnimVec2(390.0, 170.0), harness.Panel.GetNodePosition("run"));

        await harness.Main.Undo.RedoAsync();
        harness.PumpFrames(2);
        Assert.Equal("sprint", harness.Panel.Selection.Active);
        Assert.Equal(new AnimVec2(390.0, 170.0), harness.Panel.GetNodePosition("sprint"));
    }

    [Fact]
    public async Task AnimGraphPanelReadsTheRuntimeOnlyWhileItIsShown()
    {
        var nowMs = 0.0;
        var reads = 0;
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim"),
            },
            entityControllers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["hero"] = "icicle.animationGraph:anims/hero.animgraph",
            },
            now: () => nowMs += 100.0,
            onRpc: (method, _) =>
            {
                if (method != "animation.controller_state") return (false, null);
                reads++;
                return (true, new JsonObject { ["ready"] = true, ["state"] = "idle" });
            });
        await harness.Panel.OpenedAsync();
        await harness.Play.ToggleAsync();
        harness.Selection.Set(SelectionOps.Of(["hero"], "hero", StringComparer.Ordinal));
        await harness.WaitUntilAsync(() => reads > 0);

        harness.Shown = false;
        var whenHidden = reads;
        harness.PumpFrames(5);
        Assert.Equal(whenHidden, reads);

        harness.Shown = true;
        await harness.WaitUntilAsync(() => reads > whenHidden);
    }

    [Theory]
    [InlineData("active entity")]
    [InlineData("play restarted")]
    [InlineData("play app replaced")]
    public async Task AnimGraphPanelReadsTheNewRuntimeTargetAtOnceAndDropsTheAnswerForTheOldOne(string change)
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedState(graph, 0, "run");

        // Reads resume only when the test drains the pump, so a drained answer has had its say.
        var pump = new EditorTaskPump();
        var stale = new TaskCompletionSource<JsonNode?>();
        var polled = new List<string>();
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            },
            entityControllers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["heroA"] = "icicle.animationGraph:anims/hero.animgraph",
                ["heroB"] = "icicle.animationGraph:anims/hero.animgraph",
            },
            onRpcAsync: (method, p, next) =>
            {
                if (method != "animation.controller_state") return next();
                polled.Add(p!["entity"]!.GetValue<string>());
                return polled.Count == 1
                    ? stale.Task
                    : Task.FromResult<JsonNode?>(new JsonObject { ["ready"] = true, ["state"] = "idle" });
            });
        async Task PumpUntilAsync(Func<bool> done)
        {
            var deadline = Environment.TickCount64 + 3000;
            while (!done())
            {
                pump.RunScoped(() => harness.PumpFrames(1));
                pump.Drain();
                if (Environment.TickCount64 >= deadline) throw new TimeoutException($"Only {string.Join(", ", polled)} was read.");
                await Task.Delay(2);
            }
        }

        await harness.Panel.OpenedAsync();
        await harness.Play.ToggleAsync();
        harness.Selection.Set(SelectionOps.Of(["heroA"], "heroA", StringComparer.Ordinal));
        await PumpUntilAsync(() => polled.Count == 1 && harness.Tree.FindKey("node:run") is not null);

        // The clock stands still, so the next read is due to the change alone.
        switch (change)
        {
            case "active entity":
                harness.Selection.Set(SelectionOps.Of(["heroB"], "heroB", StringComparer.Ordinal));
                break;
            case "play restarted":
                await harness.Play.ToggleAsync();
                await harness.Play.ToggleAsync();
                break;
            default:
                harness.Game.Forget();
                break;
        }
        await PumpUntilAsync(() => polled.Count == 2);
        Assert.Equal(["heroA", change == "active entity" ? "heroB" : "heroA"], polled);

        // The old target's answer would show a transition into "run".
        var answering = new Thread(() => stale.SetResult(new JsonObject
        {
            ["ready"] = true,
            ["state"] = "idle",
            ["nextState"] = "run",
            ["transitioning"] = true,
            ["transitionProgress"] = 0.5,
        }));
        answering.Start();
        answering.Join();
        Assert.NotEqual(0, pump.Drain());
        pump.RunScoped(() => harness.PumpFrames(2));
        Assert.Null(harness.Tree.FindKey("progress:run"));
    }

    [Fact]
    public async Task AnimGraphAddsBoolConditionAsEqTrueAndRefitsConditionsWhenParamTypeChanges()
    {
        var graph = new AnimationGraphData(
            DefaultState: "idle",
            Parameters:
            [
                new("grounded", AnimationParameterType.Bool, 0f),
                new("jump", AnimationParameterType.Trigger, 0f),
                new("speed", AnimationParameterType.Float, 0f),
            ],
            States:
            [
                new("idle", AnimationStateKind.Clip, Clip: "icicle.animationClip:anims/idle.anim"),
                new("walk", AnimationStateKind.Clip, Clip: "icicle.animationClip:anims/walk.anim"),
            ],
            Transitions:
            [
                new("idle", "walk", 0.2f),
            ]);

        // Editing a transition, or changing a parameter's type, re-fits the conditions that test it.
        var withBoolGt = AnimGraphModel.WithUpdatedTransition(
            graph, 0, 0,
            new AnimationTransitionData("idle", "walk", 0.2f, null, [new("grounded", AnimationConditionOp.Gt, 0.5f)]));
        Assert.Equal(new AnimationConditionData("grounded", AnimationConditionOp.Eq, 1f), withBoolGt.Transitions[0].Conditions[0]);

        var withJump = graph with
        {
            Transitions = [new("idle", "walk", 0.2f, null, [new("jump", AnimationConditionOp.Set, 1f)])],
        };
        var triggerToBool = AnimGraphModel.WithUpdatedParameter(
            withJump,
            "jump",
            new AnimationParameterData("jump", AnimationParameterType.Bool, 0f));
        Assert.Equal(AnimationConditionOp.Eq, triggerToBool.Transitions[0].Conditions[0].Op);

        // Panel AddConditionAsync when first parameter is Bool must create Eq 1f (not Gt 1f!).
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/bool.animgraph"] = graph,
            });
        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/bool.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:idle") is not null);

        // Add another transition so it gets selected and shows the transition sidebar with add-cond button.
        Assert.True((await harness.Registry.RunAsync("animgraph.add-transition", new JsonObject
        {
            ["from"] = "walk",
            ["to"] = "idle",
            ["duration"] = 0.2,
        })).Ok);
        harness.PumpFrames(2);

        var addCondBtn = harness.Tree.FindKey("add-cond");
        Assert.NotNull(addCondBtn);
        addCondBtn!.Node.OnClick!.Invoke(default!);
        await harness.WaitUntilAsync(() => harness.Graph("anims/bool.animgraph").Transitions[1].Conditions.Count == 1);

        var addedCond = harness.Graph("anims/bool.animgraph").Transitions[1].Conditions[0];
        Assert.Equal("grounded", addedCond.Param);
        Assert.Equal(AnimationConditionOp.Eq, addedCond.Op);
        Assert.Equal(1f, addedCond.Value);
    }

    [Fact]
    public async Task AnimGraphPanelBumpsVersionWhenCanvasVanishesAndReframesAfterInitialLayout()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedState(graph, 0, "run");

        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/big.animgraph"] = graph,
            },
            treeWidth: 1600,
            treeHeight: 900);

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/big.animgraph" })).Ok);

        // Wait for document load while ONLY building (before Layout gives CanvasBox its real 1296x870 size).
        var deadline = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < deadline)
        {
            harness.Panel.Frame(default);
            harness.Tree.Invalidate();
            harness.Tree.Build();
            if (harness.Tree.Root is not null && FindNode(harness.Tree.Root, "node:idle") is not null) break;
            await Task.Delay(10);
        }
        var nodeBeforeLayout = FindNode(harness.Tree.Root!, "node:idle");
        Assert.NotNull(nodeBeforeLayout);
        var leftBeforeLayout = nodeBeforeLayout!.Style?.Left?.Value ?? 0.0;

        // Now run Layout so CanvasBox becomes ~1296px wide, then rebuild: view must re-center for 1296px, NOT stay stuck at 640px!
        harness.Tree.Layout();
        harness.PumpFrames(2);
        var nodeAfterLayout = FindNode(harness.Tree.Root!, "node:idle");
        Assert.NotNull(nodeAfterLayout);
        var leftAfterLayout = nodeAfterLayout!.Style?.Left?.Value ?? 0.0;
        Assert.True(leftAfterLayout > leftBeforeLayout + 150.0,
            $"Expected graph to re-center on 1600x900 panel after layout, got leftBefore={leftBeforeLayout}, leftAfter={leftAfterLayout}");

        // Now transition CanvasBox from non-null -> null (by closing/resetting panel): Version must bump when CanvasBox disappears.
        var canvasBefore = harness.Tree.FindKey("animgraph-canvas");
        Assert.NotNull(canvasBefore);
        var vBefore = harness.Panel.Version;
        // Build an empty tree (simulating panel unmounted/hidden so CanvasBox() returns null) without calling Panel.Build.
        harness.Tree.Layout();
        await harness.Panel.OpenedAsync();
        harness.PumpFrames(1);
        Assert.Null(harness.Tree.FindKey("animgraph-canvas"));
        Assert.True(harness.Panel.Version > vBefore);
    }

    [Fact]
    public async Task AnimGraphPanelStaleSidebarCallbacksNoOpAfterConcurrentDeletionAndCancelGesturesWorks()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedState(graph, 0, "run");
        (graph, _) = AnimGraphModel.WithAddedParameter(graph);
        (graph, _) = AnimGraphModel.WithAddedTransition(graph, 0, "idle", "run", 0.2f);
        (graph, _) = AnimGraphModel.WithAddedLayer(graph, "upper");

        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/safe.animgraph"] = graph,
            });
        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/safe.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:run") is not null);

        // Select "dash", start a drag gesture, cancel gestures cleanly, and type a name into a field that Undo takes away.
        Assert.True((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "dash", ["kind"] = "clip" })).Ok);
        harness.PumpFrames(2);
        await harness.Panel.EditStateNameAsync(0, "base", "dash", new FieldEdit<string>(FieldPhase.Drag, _ => "temp"));
        await harness.Panel.CancelGesturesAsync();
        harness.PumpFrames(2);

        harness.Type("ag/state/0/dash/name", "renamed_ghost");
        await harness.Main.Undo.UndoAsync();
        harness.PumpFrames(2);
        Assert.DoesNotContain(harness.Graph("anims/safe.animgraph").States, s => s.Name == "dash");

        // The text was typed for a state that is gone, so committing it does nothing.
        await Task.Delay(30);
        harness.PumpFrames(2);
        Assert.DoesNotContain(harness.Graph("anims/safe.animgraph").States, s => s.Name == "renamed_ghost");
    }

    [Fact]
    public async Task AnimGraphPanelOpenedListsRecentGraphs()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        var stored = TomlCodec.Emit(new JsonObject
        {
            ["recent"] = JsonUtil.StringArray(["anims/hero.animgraph"]),
        });
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            },
            storeOverride: new ControlledAnimLayoutStore(() => Task.FromResult<string?>(stored)));

        await harness.Panel.OpenedAsync();
        harness.PumpFrames(2);
        Assert.NotNull(harness.Tree.FindKey("recent:anims/hero.animgraph"));
    }

    [Fact]
    public async Task AnimGraphPanelOverlappingCommitsBothSucceedAndPreserveRenamedPlace()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedParameter(graph, "grounded", AnimationParameterType.Bool, 0f);

        var writeGateCount = 0;
        var write1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write3Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            },
            onRpcAsync: async (method, p, next) =>
            {
                if (method == "asset.write" && p?["path"]?.GetValue<string>() == "anims/hero.animgraph")
                {
                    var n = Interlocked.Increment(ref writeGateCount);
                    if (n == 1)
                    {
                        write1Started.TrySetResult();
                        await releaseWrite1.Task;
                    }
                    else if (n == 3)
                    {
                        write3Started.TrySetResult();
                        await releaseWrite3.Task;
                    }
                }
                return await next();
            });

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:idle") is not null);
        Assert.True((await harness.Registry.RunAsync("animgraph.move-node", new JsonObject
        {
            ["state"] = "idle",
            ["x"] = 410,
            ["y"] = 180,
        })).Ok);
        harness.PumpFrames(2);

        // Find the Bool parameter checkbox before starting the overlapping commits.
        static UiNode? FindClickable(UiNode node)
        {
            if (node.OnClick is not null) return node;
            if (node.Children is not null)
            {
                foreach (var c in node.Children)
                {
                    if (FindClickable(c) is { } found) return found;
                }
            }
            return null;
        }
        var groundedRow = harness.Tree.FindKey("ag/param/grounded/def");
        Assert.NotNull(groundedRow);
        var groundedCheckbox = FindClickable(groundedRow!.Node);
        Assert.NotNull(groundedCheckbox);

        // Commit 1: rename state "idle" -> "stand" (pauses mid-write).
        var renameTask = harness.Panel.EditStateNameAsync(0, "base", "idle", new FieldEdit<string>(FieldPhase.Set, _ => "stand"));
        await write1Started.Task;

        // Commit 2 (overlapping on the same AssetDocument): toggle "grounded" default value to true.
        groundedCheckbox!.OnClick!.Invoke(default!);

        // Release Commit 1 and wait for both commits to land on disk.
        releaseWrite1.SetResult();
        await renameTask;
        await harness.WaitUntilAsync(() =>
        {
            var g = harness.Graph("anims/hero.animgraph");
            return g.States.Any(s => s.Name == "stand") && g.Parameters.Single(p => p.Name == "grounded").DefaultValue == 1f;
        });
        harness.PumpFrames(2);

        // Both commits succeeded AND "idle"'s canvas place was cleanly renamed to "stand".
        Assert.Equal(new AnimVec2(410.0, 180.0), harness.Panel.GetNodePosition("stand"));
        var persisted = harness.Store.Text;
        Assert.Equal(new AnimVec2(410.0, 180.0), StoredLayout(persisted, "anims/hero.animgraph").Places["base"]["stand"]);
        Assert.False(StoredLayout(persisted, "anims/hero.animgraph").Places["base"].ContainsKey("idle"));

        // Also verify overlapping add-state commands both return non-null state payloads.
        var addRunTask = harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" });
        await write3Started.Task;
        var addJumpTask = harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "jump", ["kind"] = "clip" });
        releaseWrite3.SetResult();
        var runRes = await addRunTask;
        var jumpRes = await addJumpTask;
        Assert.True(runRes.Ok);
        Assert.True(jumpRes.Ok);
        Assert.Equal("run", runRes.Result?["state"]?.GetValue<string>());
        Assert.Equal("jump", jumpRes.Result?["state"]?.GetValue<string>());
    }

    [Fact]
    public async Task AnimGraphPanelStaleMaskPatternCallbackNoOpsWithoutWriteOrUndo()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        var writes = 0;
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            },
            onRpcAsync: async (method, _, next) =>
            {
                if (method == "asset.write") Interlocked.Increment(ref writes);
                return await next();
            });

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("animgraph-add-layer") is not null);

        // Add overlay layer (switches to layer 1) and add one include mask pattern.
        harness.Tree.FindKey("animgraph-add-layer")!.Node.OnClick!.Invoke(default!);
        await harness.WaitUntilAsync(() => harness.Panel.ActiveLayer == 1 && harness.Tree.FindKey("add-mask-inc") is not null);
        harness.Tree.FindKey("add-mask-inc")!.Node.OnClick!.Invoke(default!);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("ag/layer/1/mask/inc/0") is not null);
        harness.PumpFrames(2);

        // Type into pattern #0 and delete it: the text has nowhere to go, so only the deletion is written.
        var writesBefore = Volatile.Read(ref writes);
        var undoBefore = harness.Main.Undo.Depth;
        harness.Type("ag/layer/1/mask/inc/0", "Spine*");
        harness.Tree.FindKey("rm-mask-inc:0")!.Node.OnClick!.Invoke(default!);
        await harness.WaitUntilAsync(() => harness.Graph("anims/hero.animgraph").Layers[0].Mask is null);
        await Task.Delay(50);
        harness.PumpFrames(2);

        Assert.Equal(writesBefore + 1, Volatile.Read(ref writes));
        Assert.Equal(undoBefore + 1, harness.Main.Undo.Depth);
        Assert.Null(harness.Graph("anims/hero.animgraph").Layers[0].Mask);
    }

    [Fact]
    public async Task AnimGraphClipFieldReportsAReferenceToAnotherKindAndWritesNothing()
    {
        var writes = 0;
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim"),
            },
            onRpc: (method, _) =>
            {
                if (method == "asset.write") writes++;
                return (false, null);
            },
            pickAsset: static (_, _, _, _) => Task.FromResult<(bool, string?)>((true, "icicle.texture:hero.png")));

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:idle") is not null);
        Assert.True((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("ag/state/0/run/clip") is not null);
        var before = harness.Docs["anims/hero.animgraph"].DeepClone();
        var (writesBefore, undoBefore) = (writes, harness.Main.Undo.Position);

        FindNode(harness.Tree.FindKey("ag/state/0/run/clip")!.Node, "asset")!.OnClick!(
            new UiPointerEvent("asset", "asset", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
        await harness.WaitUntilAsync(() => harness.Toasts.Count > 0);

        var toast = Assert.Single(harness.Toasts);
        Assert.Equal(ToastKind.Error, toast.Kind);
        Assert.Contains("icicle.animationClip", toast.Detail, StringComparison.Ordinal);

        // The add-state command's clip argument goes through the same rule and fails as a command.
        Assert.False((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject
        {
            ["name"] = "hit",
            ["clip"] = "icicle.texture:hero.png",
        })).Ok);

        harness.PumpFrames(2);
        Assert.Equal(writesBefore, writes);
        Assert.Equal(undoBefore, harness.Main.Undo.Position);
        Assert.True(JsonNode.DeepEquals(before, harness.Docs["anims/hero.animgraph"]));
    }

    private static UiNode? FindNode(UiNode root, string key)
    {
        if (string.Equals(root.Key, key, StringComparison.Ordinal)) return root;
        if (root.Children is not null)
        {
            foreach (var c in root.Children)
            {
                if (FindNode(c, key) is { } found) return found;
            }
        }
        return null;
    }

    [Fact]
    public async Task AnimGraphNumberFieldsReportAValueThatOverflowsFloatAndWriteNothing()
    {
        var graph = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim");
        (graph, _) = AnimGraphModel.WithAddedParameter(graph, "speed", AnimationParameterType.Float, 0.5f);
        (graph, _) = AnimGraphModel.WithAddedState(graph, 0, "run");
        var writes = 0;
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = graph,
            },
            onRpc: (method, _) =>
            {
                if (method == "asset.write") writes++;
                return (false, null);
            });

        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:idle") is not null);
        Assert.True((await harness.Registry.RunAsync("animgraph.add-transition", new JsonObject { ["from"] = "idle", ["to"] = "run" })).Ok);
        harness.PumpFrames(2);
        harness.Tree.FindKey("add-cond")!.Node.OnClick!.Invoke(default!);
        await harness.WaitUntilAsync(() => harness.Graph("anims/hero.animgraph").Transitions[0].Conditions.Count == 1);
        harness.PumpFrames(2);
        var before = harness.Docs["anims/hero.animgraph"].DeepClone();
        var (writesBefore, undoBefore) = (writes, harness.Main.Undo.Position);

        // 1e39 is a finite double that becomes infinity as a float.
        harness.Type("ag/param/speed/def", "1e39");
        harness.Key("Enter");
        await harness.WaitUntilAsync(() => harness.Toasts.Count == 1);
        harness.PumpFrames(2);
        harness.Type("ag/trans/0/0/cond/0/val", "1e39");
        harness.Key("Enter");
        await harness.WaitUntilAsync(() => harness.Toasts.Count == 2);

        Assert.All(harness.Toasts, t => Assert.Equal(ToastKind.Error, t.Kind));
        harness.PumpFrames(2);
        Assert.Equal(writesBefore, writes);
        Assert.Equal(undoBefore, harness.Main.Undo.Position);
        Assert.True(JsonNode.DeepEquals(before, harness.Docs["anims/hero.animgraph"]));
    }

    [Fact]
    public async Task OpeningAnotherGraphCommitsTheNameTypedForTheFirst()
    {
        var harness = CreateHarness(
            initialGraphs: new Dictionary<string, AnimationGraphData>(StringComparer.Ordinal)
            {
                ["anims/hero.animgraph"] = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim"),
                ["anims/other.animgraph"] = AnimGraphModel.DefaultGraph("icicle.animationClip:anims/idle.anim"),
            });
        await harness.Panel.OpenedAsync();
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/hero.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Tree.FindKey("node:idle") is not null);
        Assert.True((await harness.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" })).Ok);
        harness.PumpFrames(2);

        harness.Type("ag/state/0/run/name", "sprint");
        Assert.True((await harness.Registry.RunAsync("animgraph.open", new JsonObject { ["path"] = "anims/other.animgraph" })).Ok);
        await harness.WaitUntilAsync(() => harness.Graph("anims/hero.animgraph").States.Any(static s => s.Name == "sprint"));

        Assert.DoesNotContain(harness.Graph("anims/other.animgraph").States, static s => s.Name == "sprint");
    }

    private static AnimGraphLayout StoredLayout(string? storeText, string path) =>
        AnimGraphModel.ReadLayout(TomlCodec.Parse(storeText!)[path] as JsonObject);

    private sealed class ControlledAnimLayoutStore(Func<Task<string?>> readAsync) : ILayoutStore
    {
        public string? Text { get; private set; }
        public Task<string?> ReadAsync() => readAsync();
        public Task WriteAsync(string content)
        {
            Text = content;
            return Task.CompletedTask;
        }
    }

    private sealed class AnimGraphHarness
    {
        public required AppSession Main { get; init; }
        public required AppSession Game { get; init; }
        public required SelectionModel Selection { get; init; }
        public required EditorCommandRegistry Registry { get; init; }
        public required AnimGraphPanel Panel { get; init; }
        public required UiTree Tree { get; init; }
        public required UiSurface Surface { get; init; }
        public required MemoryAnimLayoutStore Store { get; init; }
        public required Dictionary<string, JsonObject> Docs { get; init; }
        public required CorePanelTestHarness.PlayDriver Play { get; init; }
        public required List<EditorToast> Toasts { get; init; }

        public AnimationGraphData Graph(string path) => AnimGraphModel.FromJson(Docs[path], path);
        public bool HasGraph(string path) => Docs.ContainsKey(path);

        /// <summary>Whether the dock shows the panel.</summary>
        public bool Shown { get; set; } = true;

        public void PumpFrames(int count)
        {
            for (var i = 0; i < count; i++)
            {
                Panel.Frame(new PanelFrame(0, 0, Shown));
                Tree.Invalidate();
                Tree.Build();
                Tree.Layout();
                Surface.Update();
            }
        }

        public void Key(string key, InputModifier modifiers = InputModifier.None) =>
            Surface.Dispatch(new KeyInputEvent("main", KeyPhase.Down, key, key, Modifiers: modifiers));

        /// <summary>Opens the field under <paramref name="key"/> for editing and types over what it holds.</summary>
        public void Type(string key, string text)
        {
            var field = Tree.FindKey(key)!.Id;
            Surface.Focus(Tree.PaintList.First(n => n.Node.Role == UiRole.Textbox && n.Id.StartsWith(field + "/", StringComparison.Ordinal)).Id);
            // A number opens on Enter; a text field has nothing to commit yet.
            Key("Enter");
            PumpFrames(2);
            Key("a", InputModifier.Control);
            Surface.Dispatch(new TextInputEvent("main", text));
            PumpFrames(1);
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
        public List<EditorToast> Toasts { get; } = [];
        public void Toast(EditorToast toast) => Toasts.Add(toast);
    }

    private static AnimGraphHarness CreateHarness(
        Dictionary<string, AnimationGraphData> initialGraphs,
        Dictionary<string, string>? entityControllers = null,
        Func<double>? now = null,
        Func<string, JsonObject?, (bool Handled, JsonNode? Result)>? onRpc = null,
        Func<string, JsonObject?, Func<Task<JsonNode?>>, Task<JsonNode?>>? onRpcAsync = null,
        ILayoutStore? storeOverride = null,
        Action? onRebuild = null,
        double treeWidth = 1024,
        double treeHeight = 520,
        Func<CommandContext, string, string?, string?, Task<(bool Picked, string? Ref)>>? pickAsset = null)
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
        Task<JsonNode?> DefaultHandleRpc(string method, JsonObject? p)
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
                    if (p["create"]?.GetValue<bool>() == true && docs.ContainsKey(path))
                        throw IcicleError.Conflict(path, "already exists");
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
            CorePanelTestHarness.EngineSchemas.Check(method, parameters);
            // As a real transport, it answers on no particular thread; the caller resumes on its own.
            var result = await (onRpcAsync is not null
                ? onRpcAsync(method, parameters, () => DefaultHandleRpc(method, parameters))
                : DefaultHandleRpc(method, parameters)).ConfigureAwait(false);
            return (string?)new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["result"] = result ?? new JsonObject(),
            }.ToJsonString();
        };
        var main = new AppSession(new AppSessionOptions("main", Connect, selection, now ?? (() => 0.0)));
        var game = new AppSession(new AppSessionOptions("play", Connect, selection, now ?? (() => 0.0)));

        var store = new MemoryAnimLayoutStore();
        var activeStore = storeOverride ?? store;
        var play = new CorePanelTestHarness.PlayDriver(main, game);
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
            Toast: t => services.Toast(t),
            Rebuild: onRebuild ?? (() => { }),
            Now: now ?? (() => 0.0),
            Store: () => activeStore,
            Selection: () => selection.Current,
            Play: play.Session,
            PickAssetAsync: pickAsset));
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
            return ui.Memo("panel:anim-graph", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx) with { Panel = PanelIds.AnimGraph });
        }, width: treeWidth, height: treeHeight);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        return new AnimGraphHarness
        {
            Main = main,
            Game = game,
            Selection = selection,
            Registry = registry,
            Panel = panel,
            Tree = tree,
            Surface = surface,
            Store = store,
            Docs = docs,
            Play = play,
            Toasts = services.Toasts,
        };
    }
}
