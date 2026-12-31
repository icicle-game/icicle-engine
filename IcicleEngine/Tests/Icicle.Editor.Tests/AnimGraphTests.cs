using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Editor.AnimGraph;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.Selection;
using Icicle.UI;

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

    private const string Hero = "anims/hero.animgraph";
    private const string Other = "anims/other.animgraph";
    private const string Idle = "icicle.animationClip:anims/idle.anim";

    [Fact]
    public async Task AnimGraphPanelCommandsUndoRedoMultiLayerAndBoundaryChecks()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.DefaultGraph(Idle));
        Assert.Equal(Hero, rig.Panel.State().Path);

        // Add Clip, 1D BlendTree, and 2D BlendTree states.
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" });
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "loco1d", ["kind"] = "1d" });
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "strafe2d", ["kind"] = "2d" });
        await rig.FramesAsync();
        Assert.NotNull(rig.Find("node:run"));
        Assert.NotNull(rig.Find("node:loco1d"));
        Assert.NotNull(rig.Find("node:strafe2d"));

        // Add transitions & set default state.
        await rig.RunAsync("animgraph.add-transition", new JsonObject { ["from"] = "idle", ["to"] = "run", ["duration"] = 0.25, ["exitTime"] = 0.85 });
        await rig.RunAsync("animgraph.set-default-state", new JsonObject { ["state"] = "run" });
        Assert.Equal("run", rig.Graph().DefaultState);
        Assert.Single(rig.Graph().Transitions);

        // Where a node is moved to is kept in the layout, not in the graph.
        await rig.MoveAsync("run", 410, 180);
        Assert.Equal(new AnimVec2(410.0, 180.0), rig.Panel.GetNodePosition("run"));
        Assert.Equal(new AnimVec2(410.0, 180.0), rig.Places(Hero)["base"]["run"]);

        await rig.RunAsync("animgraph.frame-all");
        await rig.FramesAsync();

        // Undo & Redo the node move.
        await rig.UndoAsync();
        Assert.NotEqual(new AnimVec2(410.0, 180.0), rig.Panel.GetNodePosition("run"));
        await rig.RedoAsync();
        Assert.Equal(new AnimVec2(410.0, 180.0), rig.Panel.GetNodePosition("run"));

        // Delete transition and state.
        await rig.RunAsync("animgraph.delete", new JsonObject { ["transition"] = 0 });
        Assert.Empty(rig.Graph().Transitions);
        await rig.RunAsync("animgraph.delete", new JsonObject { ["states"] = new JsonArray("strafe2d") });
        await rig.FramesAsync();
        Assert.Null(rig.Find("node:strafe2d"));

        // Add overlay layer via tab bar button, verify switch and removal.
        rig.Apps.Click("animgraph-add-layer");
        await rig.Apps.UntilAsync(() => rig.Panel.ActiveLayer == 1 && rig.Graph().Layers.Count == 1);
        await rig.FramesAsync();
        rig.Apps.Click("animgraph-remove-layer");
        await rig.Apps.UntilAsync(() => rig.Panel.ActiveLayer == 0 && rig.Graph().Layers.Count == 0);
        await rig.FramesAsync();

        await rig.RunAsync("animgraph.new", new JsonObject { ["path"] = "anims/new_graph.animgraph" });
        await rig.Apps.UntilAsync(() => rig.Panel.State().Path == "anims/new_graph.animgraph" && rig.Find("node:idle") is not null);
        Assert.Equal("idle", rig.Graph("anims/new_graph.animgraph").DefaultState);
    }

    [Fact]
    public async Task ANewGraphWhoseNameIsTakenGetsTheNextFreeNameAndLeavesTheOthers()
    {
        await using var rig = await Rig.StartAsync(new() { [Hero] = AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph(Idle), 0, "sprint").Graph });
        var before = rig.Apps.Text(Hero);

        var second = await rig.RunAsync("animgraph.new", new JsonObject { ["path"] = Hero });
        var third = await rig.RunAsync("animgraph.new", new JsonObject { ["path"] = "anims/hero" });

        Assert.Equal("anims/hero-2.animgraph", second!["path"]!.GetValue<string>());
        Assert.Equal("anims/hero-3.animgraph", third!["path"]!.GetValue<string>());
        Assert.Equal(before, rig.Apps.Text(Hero));
    }

    [Fact]
    public async Task AnimGraphPanelFollowsTheGraphOfTheActiveEntitysController()
    {
        await using var rig = await Rig.StartAsync(
            new()
            {
                [Hero] = AnimGraphModel.DefaultGraph(Idle),
                [Other] = AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph(Idle), 0, "sprint").Graph,
            },
            controllers: ["hero"]);
        await rig.Apps.SpawnAsync("crate");

        rig.Select("hero");
        await rig.Apps.UntilAsync(() => rig.Panel.State().Path == Hero && rig.Find("node:idle") is not null);

        // With another graph open by hand, the toolbar offers the selected entity's graph.
        rig.Select("crate");
        await rig.RunAsync("animgraph.open", new JsonObject { ["path"] = Other });
        await rig.Apps.UntilAsync(() => rig.Panel.State().Path == Other && rig.Find("node:sprint") is not null);
        rig.Select("hero");
        await rig.Apps.UntilAsync(() => rig.Find("entity-graph") is not null);
        Assert.Equal(Other, rig.Panel.State().Path);
    }

    [Fact]
    public async Task OpeningAProjectClosesTheGraphAndDropsTheSelectionAndTheActiveLayer()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.WithAddedLayer(AnimGraphModel.DefaultGraph(Idle), desiredName: "upper", initialClip: Idle).Graph);
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip", ["layer"] = 1 });
        var before = rig.Panel.State();
        Assert.Equal(1, before.ActiveLayer);
        Assert.Equal("run", Assert.Single(before.States));

        await rig.Panel.OpenedAsync();
        var after = rig.Panel.State();
        Assert.Null(after.Path);
        Assert.Equal(0, after.ActiveLayer);
        Assert.Empty(after.States);
        Assert.Equal(-1, after.SelectedTransition);
    }

    /// <summary>A graph that goes from <c>idle</c> to <c>run</c> for two seconds once its Trigger <c>jump</c> is set.</summary>
    private static AnimationGraphData Jumper()
    {
        var (graph, _) = AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph(Idle), 0, "run");
        graph = AnimGraphModel.WithUpdatedState(graph, 0, "run", graph.States[1] with { Clip = Idle });
        (graph, _) = AnimGraphModel.WithAddedParameter(graph, "jump", AnimationParameterType.Trigger, 0f);
        (graph, _) = AnimGraphModel.WithAddedParameter(graph, "aiming", AnimationParameterType.Bool, 0f);
        (graph, _) = AnimGraphModel.WithAddedParameter(graph, "speed", AnimationParameterType.Float, 3f);
        return graph with { Transitions = [new("idle", "run", 2f, null, [new("jump", AnimationConditionOp.Set, 1f)])] };
    }

    [Fact]
    public async Task AnimGraphPanelShowsTheTransitionOfThePlayingControllerAndSetsItsParameters()
    {
        await using var rig = await Rig.StartAsync(new() { [Hero] = Jumper() }, controllers: ["hero"]);
        rig.Select("hero");
        await rig.Apps.UntilAsync(() => rig.Find("node:run") is not null);

        await rig.Apps.PlayAsync();
        await rig.Apps.UntilAsync(() => rig.Find("trigger:jump") is not null);
        Assert.Null(rig.Find("progress:run"));

        rig.Apps.Click("trigger:jump");
        await rig.Apps.UntilAsync(() => rig.Find("progress:run") is not null);
        Assert.Equal("jump", Assert.Single(rig.Apps.Sent("animation.controller_set_param", "play"))["name"]!.GetValue<string>());
        await rig.Apps.UntilAsync(() => rig.Find("progress:run") is null);

        async Task<string> ParameterAsync(string name) =>
            (await rig.Apps.Game.CallAsync("animation.controller_state", new JsonObject { ["entity"] = "hero" }))!["parameters"]![name]!.ToJsonString();
        Assert.NotNull(rig.Find("ag/live/speed"));
        Assert.Equal(("false", "3"), (await ParameterAsync("aiming"), await ParameterAsync("speed")));
        rig.Apps.Click(rig.Apps.Tree.PaintList.Single(n => n.Node is { Role: UiRole.Checkbox, Name: "aiming" }).Id);
        await rig.Apps.SettleAsync();
        Assert.Equal("true", await ParameterAsync("aiming"));

        await rig.Apps.PlayAsync();
        Assert.Null(rig.Find("trigger:jump"));
    }

    [Fact]
    public async Task AnimGraphPanelStateAndLayerRenamePreservesPlacesSelectionAndUndoRedo()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.DefaultGraph(Idle));
        var at = new AnimVec2(410.0, 180.0);
        bool Has(string state) => rig.Graph().States.Any(s => s.Name == state);

        // Add state "run" (auto-selected) and move it to a custom canvas position.
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" });
        await rig.MoveAsync("run", 410, 180);

        // Preview-phase (Drag) edits on state name must NOT mutate the document, clear selection, or unmount the textbox!
        await rig.NameAsync("run", FieldPhase.Drag, "s");
        await rig.FramesAsync();
        Assert.True(Has("run"));
        Assert.NotNull(rig.Find("ag/state/0/run/name"));
        await rig.NameAsync("run", FieldPhase.Cancel, "run");
        await rig.FramesAsync();

        // Rename "run" -> "sprint" via the sidebar state name text input.
        await rig.TypeAsync("ag/state/0/run/name", "sprint");
        rig.Apps.Key("Enter");
        await rig.Apps.UntilAsync(() => Has("sprint"));
        await rig.FramesAsync();

        // Renamed state must keep its canvas position, stay selected, and update the persisted store.
        Assert.Equal(at, rig.Panel.GetNodePosition("sprint"));
        Assert.NotNull(rig.Find("ag/state/0/sprint/name"));
        Assert.Equal(at, rig.Places(Hero)["base"]["sprint"]);
        Assert.False(rig.Places(Hero)["base"].ContainsKey("run"));

        // Undo must restore both state name and its moved canvas position & selection!
        await rig.UndoAsync();
        Assert.True(Has("run"));
        Assert.Equal(at, rig.Panel.GetNodePosition("run"));
        Assert.NotNull(rig.Find("ag/state/0/run/name"));
        Assert.Equal(at, rig.Places(Hero)["base"]["run"]);
        Assert.False(rig.Places(Hero)["base"].ContainsKey("sprint"));

        // Redo must re-apply both state name and its moved canvas position & selection!
        await rig.RedoAsync();
        Assert.True(Has("sprint"));
        Assert.Equal(at, rig.Panel.GetNodePosition("sprint"));
        Assert.NotNull(rig.Find("ag/state/0/sprint/name"));

        // Add an overlay layer, move its state, rename the layer, and verify Undo/Redo restores layer places!
        rig.Apps.Click("animgraph-add-layer");
        await rig.Apps.UntilAsync(() => rig.Panel.ActiveLayer == 1 && rig.Graph().Layers.Count == 1);
        await rig.FramesAsync();
        var (layer, state) = (rig.Graph().Layers[0].Name, rig.Graph().Layers[0].States[0].Name);
        at = new AnimVec2(520.0, 260.0);
        await rig.RunAsync("animgraph.move-node", new JsonObject { ["state"] = state, ["x"] = 520, ["y"] = 260, ["layer"] = 1 });
        await rig.FramesAsync();
        Assert.Equal(at, rig.Panel.GetNodePosition(state));

        await rig.TypeAsync("ag/layer/1/name", "upper_body");
        rig.Apps.Key("Tab");
        await rig.Apps.UntilAsync(() => rig.Graph().Layers[0].Name == "upper_body");
        await rig.FramesAsync();
        Assert.Equal(at, rig.Panel.GetNodePosition(state));

        await rig.UndoAsync();
        Assert.Equal(layer, rig.Graph().Layers[0].Name);
        Assert.Equal(at, rig.Panel.GetNodePosition(state));
        Assert.Equal(at, rig.Places(Hero)[layer][state]);

        await rig.RedoAsync();
        Assert.Equal("upper_body", rig.Graph().Layers[0].Name);
        Assert.Equal(at, rig.Panel.GetNodePosition(state));
    }

    [Fact]
    public async Task ARenameOfAGraphThatChangedOnDiskMovesNoPlaceAndIsNoUndoStep()
    {
        var graph = AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph(Idle), 0, "run").Graph;
        await using var rig = await Rig.OpenAsync(graph);
        await rig.MoveAsync("run", 320, 140);
        var undo = rig.Apps.Undo.Position;
        var outside = AnimGraphModel.ToToml(AnimGraphModel.WithAddedState(graph, 0, "external").Graph);
        rig.Apps.Files.SetText(Hero, outside);

        await rig.NameAsync("run", FieldPhase.Set, "sprint");
        await rig.FramesAsync();

        Assert.Equal(outside, rig.Apps.Text(Hero));
        Assert.True(rig.Places(Hero)["base"].ContainsKey("run"));
        Assert.False(rig.Places(Hero)["base"].ContainsKey("sprint"));
        Assert.Equal(undo, rig.Apps.Undo.Position);
        Assert.Single(rig.Apps.Toasts);
    }

    [Fact]
    public async Task AnimGraphPanelSwitchingGraphMidCommitDoesNotCrossContaminateOtherGraph()
    {
        await using var rig = await Rig.OpenAsync(
            AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph(Idle), 0, "run").Graph,
            AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph(Idle), 0, "jump").Graph);
        await rig.MoveAsync("run", 450, 210);

        // Start renaming "run" -> "sprint" on the first graph, and pause mid-write.
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Apps.Hold = ("asset.write", written.Task);
        Task rename = null!;
        rig.Apps.Run(() => rename = rig.Panel.EditStateNameAsync(0, "base", "run", new FieldEdit<string>(FieldPhase.Set, static _ => "sprint")));
        await rig.Apps.UntilAsync(() => rig.Writes == 1);
        rig.Apps.Hold = null;

        // While that write is in flight, switch to the other graph and add a state there, which selects it.
        await rig.RunAsync("animgraph.open", new JsonObject { ["path"] = Other });
        await rig.Apps.UntilAsync(() => rig.Find("node:jump") is not null);
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "dash", ["kind"] = "clip" });
        Assert.Equal("dash", rig.Panel.Selection.Active);

        written.SetResult();
        await rig.Apps.DoAsync(() => rename);
        await rig.FramesAsync();

        Assert.Equal("dash", rig.Panel.Selection.Active);
        Assert.Equal(new AnimVec2(450.0, 210.0), rig.Places(Hero)["base"]["sprint"]);
        Assert.False(rig.Places(Other).TryGetValue("base", out var places) && places.ContainsKey("sprint"));
    }

    [Fact]
    public async Task AnimGraphPanelRenameUndoRedoPreservesSelectionWhenRebuildRunsSynchronously()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph(Idle), 0, "run").Graph);
        var rebuilding = false;
        rig.Rebuild = () =>
        {
            if (rebuilding) return;
            rebuilding = true;
            rig.Apps.Tree.Invalidate();
            rig.Apps.Tree.Build();
            rebuilding = false;
        };
        await rig.MoveAsync("run", 390, 170);

        await rig.NameAsync("run", FieldPhase.Set, "sprint");
        await rig.FramesAsync();
        Assert.Equal("sprint", rig.Panel.Selection.Active);
        Assert.Equal(new AnimVec2(390.0, 170.0), rig.Panel.GetNodePosition("sprint"));

        // Undo must NOT wipe selection even when Rebuild builds synchronously during undo!
        await rig.UndoAsync();
        Assert.Equal("run", rig.Panel.Selection.Active);
        Assert.Equal(new AnimVec2(390.0, 170.0), rig.Panel.GetNodePosition("run"));

        await rig.RedoAsync();
        Assert.Equal("sprint", rig.Panel.Selection.Active);
        Assert.Equal(new AnimVec2(390.0, 170.0), rig.Panel.GetNodePosition("sprint"));
    }

    [Fact]
    public async Task AnimGraphPanelReadsTheRuntimeOnlyWhileItIsShown()
    {
        await using var rig = await Rig.StartAsync(new() { [Hero] = AnimGraphModel.DefaultGraph(Idle) }, controllers: ["hero"]);
        await rig.Apps.PlayAsync();
        rig.Select("hero");
        await rig.Apps.UntilAsync(() => rig.RuntimeReads.Count > 0);

        rig.Apps.Shown = false;
        await rig.FramesAsync();
        var whenHidden = rig.RuntimeReads.Count;
        await rig.Apps.SettleAsync();
        Assert.Equal(whenHidden, rig.RuntimeReads.Count);

        rig.Apps.Shown = true;
        await rig.Apps.UntilAsync(() => rig.RuntimeReads.Count > whenHidden);
    }

    [Theory]
    [InlineData("active entity")]
    [InlineData("play restarted")]
    [InlineData("play app replaced")]
    public async Task AnimGraphPanelReadsTheNewRuntimeTargetAtOnceAndDropsTheAnswerForTheOldOne(string change)
    {
        await using var rig = await Rig.StartAsync(new() { [Hero] = Jumper() }, controllers: ["heroA", "heroB"]);
        await rig.Apps.PlayAsync();
        rig.Select("heroA");
        await rig.Apps.UntilAsync(() => rig.Find("trigger:jump") is not null);
        // The first read of a target finds heroA on its way into "run", and its answer is late.
        await rig.Apps.Game.CallAsync("animation.controller_set_param", new JsonObject { ["entity"] = "heroA", ["name"] = "jump" });
        rig.Select("heroB");
        await rig.Apps.UntilAsync(() => rig.RuntimeReads[^1] == "heroB");
        await rig.Apps.SettleAsync();
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Apps.Hold = ("animation.controller_state", late.Task);
        rig.Select("heroA");
        await rig.Apps.UntilAsync(() => rig.RuntimeReads[^1] == "heroA");
        rig.Apps.Hold = null;
        await rig.Apps.Game.CallAsync("world.insert_components", new JsonObject
        {
            ["entity"] = "heroA",
            ["components"] = new JsonObject { ["icicle.AnimationController"] = new JsonObject { ["graph"] = $"{AnimGraphModel.GraphKind}:{Hero}" } },
        });
        var reads = rig.RuntimeReads.Count;

        // The clock stands still, so the next read is due to the change alone.
        rig.Apps.FrameMs = 0.0;
        switch (change)
        {
            case "active entity":
                rig.Select("heroB");
                break;
            case "play restarted":
                await rig.Apps.PlayAsync();
                await rig.Apps.PlayAsync();
                break;
            default:
                rig.Apps.Game.Forget();
                break;
        }
        await rig.Apps.UntilAsync(() => rig.RuntimeReads.Count > reads);
        Assert.Equal([change == "active entity" ? "heroB" : "heroA"], rig.RuntimeReads.Skip(reads));

        late.SetResult();
        await rig.Apps.UntilAsync(() => rig.Apps.Late.Count > 0);
        Assert.Contains("\"transitioning\":true", rig.Apps.Late[0], StringComparison.Ordinal);
        for (var i = 0; i < 20; i++)
        {
            await rig.Apps.FrameAsync();
            Assert.Null(rig.Find("progress:run"));
        }
    }

    [Fact]
    public void AnimGraphModelRefitsTheConditionsThatTestAParameterWhenItsTypeChanges()
    {
        var graph = new AnimationGraphData(
            DefaultState: "idle",
            Parameters: [new("grounded", AnimationParameterType.Bool, 0f), new("jump", AnimationParameterType.Trigger, 0f)],
            States: [new("idle", AnimationStateKind.Clip, Clip: Idle), new("walk", AnimationStateKind.Clip, Clip: Idle)],
            Transitions: [new("idle", "walk", 0.2f, null, [new("jump", AnimationConditionOp.Set, 1f)])]);

        var withBoolGt = AnimGraphModel.WithUpdatedTransition(
            graph, 0, 0,
            new AnimationTransitionData("idle", "walk", 0.2f, null, [new("grounded", AnimationConditionOp.Gt, 0.5f)]));
        Assert.Equal(new AnimationConditionData("grounded", AnimationConditionOp.Eq, 1f), withBoolGt.Transitions[0].Conditions[0]);

        var triggerToBool = AnimGraphModel.WithUpdatedParameter(
            graph, "jump", new AnimationParameterData("jump", AnimationParameterType.Bool, 0f));
        Assert.Equal(AnimationConditionOp.Eq, triggerToBool.Transitions[0].Conditions[0].Op);
    }

    [Fact]
    public async Task ANewConditionOnABoolParameterTestsThatItIsTrue()
    {
        await using var rig = await Rig.OpenAsync(new AnimationGraphData(
            DefaultState: "idle",
            Parameters: [new("grounded", AnimationParameterType.Bool, 0f), new("speed", AnimationParameterType.Float, 0f)],
            States: [new("idle", AnimationStateKind.Clip, Clip: Idle), new("walk", AnimationStateKind.Clip, Clip: Idle)],
            Transitions: []));

        // A new transition is selected, so the sidebar shows it.
        await rig.RunAsync("animgraph.add-transition", new JsonObject { ["from"] = "walk", ["to"] = "idle", ["duration"] = 0.2 });
        await rig.FramesAsync();
        rig.Press("add-cond");
        await rig.Apps.UntilAsync(() => rig.Graph().Transitions[0].Conditions.Count == 1);

        Assert.Equal(new AnimationConditionData("grounded", AnimationConditionOp.Eq, 1f), rig.Graph().Transitions[0].Conditions[0]);
    }

    [Fact]
    public async Task AStateAndAParameterSayTheirChoicesByName()
    {
        await using var rig = await Rig.OpenAsync(new AnimationGraphData(
            DefaultState: "idle",
            Parameters: [new("speed", AnimationParameterType.Float, 0f)],
            States: [new("idle", AnimationStateKind.Clip, Clip: Idle, Mode: AnimationWrap.Once)],
            Transitions: []));
        var card = rig.Find("node:idle")!;
        rig.Apps.Pointer(PointerPhase.Down, card.X + 20.0, card.Y + 12.0);
        rig.Apps.Pointer(PointerPhase.Up, card.X + 20.0, card.Y + 12.0);
        await rig.FramesAsync();

        string Shown(string field) => rig.Apps.Tree.PaintList.Single(n => n.Id.Contains($"/{field}/", StringComparison.Ordinal) && n.Node.Key == "value").Node.Text!.PlainText;
        Assert.Equal(("Once", "Float"), (Shown("ag/state/0/idle/mode"), Shown("ag/param/speed/type")));
    }

    [Fact]
    public async Task AnimGraphPanelBumpsVersionWhenCanvasVanishesAndReframesAfterInitialLayout()
    {
        await using var rig = await Rig.StartAsync(
            new() { [Hero] = AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph(Idle), 0, "run").Graph }, window: (1600, 940));
        await rig.RunAsync("animgraph.open", new JsonObject { ["path"] = Hero });
        double Left() => FindNode(rig.Apps.Tree.Root!, "node:idle")!.Style?.Left?.Value ?? 0.0;

        // Centered in the canvas of the whole window, not in the one assumed before the first layout.
        await rig.Apps.UntilAsync(() => rig.Find("node:idle") is not null);
        await rig.FramesAsync();
        var canvas = rig.Find("animgraph-canvas")!;
        Assert.InRange(canvas.Width, 1200.0, 1600.0);
        Assert.InRange(Left(), (canvas.Width / 2.0) - 400.0, canvas.Width / 2.0);

        var version = rig.Panel.Version;
        await rig.Apps.DoAsync(rig.Panel.OpenedAsync);
        await rig.FramesAsync();
        Assert.Null(rig.Find("animgraph-canvas"));
        Assert.True(rig.Panel.Version > version);
    }

    [Fact]
    public async Task ANameTypedForAStateThatUndoTookAwayDoesNothing()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.WithAddedState(AnimGraphModel.DefaultGraph(Idle), 0, "run").Graph);
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "dash", ["kind"] = "clip" });
        await rig.FramesAsync();
        await rig.NameAsync("dash", FieldPhase.Drag, "temp");
        await rig.Apps.DoAsync(rig.Panel.CancelGesturesAsync);
        await rig.FramesAsync();

        await rig.TypeAsync("ag/state/0/dash/name", "renamed_ghost");
        await rig.UndoAsync();
        await rig.Apps.SettleAsync();

        Assert.Equal(["idle", "run"], rig.Graph().States.Select(static s => s.Name));
    }

    [Fact]
    public async Task AnimGraphPanelOpenedListsRecentGraphs()
    {
        var stored = TomlCodec.Emit(new JsonObject { ["recent"] = JsonUtil.StringArray([Hero]) });
        await using var rig = await Rig.StartAsync(new() { [Hero] = AnimGraphModel.DefaultGraph(Idle) }, stored: stored);

        await rig.Apps.UntilAsync(() => rig.Find($"recent:{Hero}") is not null);
    }

    [Fact]
    public async Task AnimGraphPanelOverlappingCommitsBothSucceedAndPreserveRenamedPlace()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.WithAddedParameter(AnimGraphModel.DefaultGraph(Idle), "grounded", AnimationParameterType.Bool, 0f).Graph);
        await rig.MoveAsync("idle", 410, 180);
        static UiNode? Clickable(UiNode node) =>
            node.OnClick is not null ? node : node.Children?.Select(Clickable).FirstOrDefault(static found => found is not null);
        var grounded = Clickable(rig.Find("ag/param/grounded/def")!.Node)!;

        // While the rename of "idle" is written, the default of "grounded" is switched on.
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Apps.Hold = ("asset.write", written.Task);
        Task rename = null!;
        rig.Apps.Run(() => rename = rig.Panel.EditStateNameAsync(0, "base", "idle", new FieldEdit<string>(FieldPhase.Set, static _ => "stand")));
        await rig.Apps.UntilAsync(() => rig.Writes == 1);
        rig.Apps.Run(() => grounded.OnClick!(default!));
        written.SetResult();
        await rig.Apps.DoAsync(() => rename);
        await rig.Apps.UntilAsync(() => rig.Graph().Parameters.Single(static p => p.Name == "grounded").DefaultValue == 1f);
        await rig.FramesAsync();

        Assert.Contains(rig.Graph().States, static s => s.Name == "stand");
        Assert.Equal(new AnimVec2(410.0, 180.0), rig.Panel.GetNodePosition("stand"));
        Assert.Equal(new AnimVec2(410.0, 180.0), rig.Places(Hero)["base"]["stand"]);
        Assert.False(rig.Places(Hero)["base"].ContainsKey("idle"));

        // Overlapping commands each answer with the state they made.
        var added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = rig.Writes;
        rig.Apps.Hold = ("asset.write", added.Task);
        Task<CommandOutcome> Add(string name)
        {
            Task<CommandOutcome> adding = null!;
            rig.Apps.Run(() => adding = rig.Apps.Registry.RunAsync("animgraph.add-state", new JsonObject { ["name"] = name, ["kind"] = "clip" }));
            return adding;
        }
        var run = Add("run");
        await rig.Apps.UntilAsync(() => rig.Writes > before);
        var jump = Add("jump");
        added.SetResult();
        await rig.Apps.UntilAsync(() => run.IsCompleted && jump.IsCompleted);
        Assert.Equal("run", (await run).Result?["state"]?.GetValue<string>());
        Assert.Equal("jump", (await jump).Result?["state"]?.GetValue<string>());
    }

    [Fact]
    public async Task ATextTypedForAMaskPatternThatIsDeletedIsNotWritten()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.DefaultGraph(Idle));

        // Add overlay layer (switches to layer 1) and add one include mask pattern.
        rig.Apps.Click("animgraph-add-layer");
        await rig.Apps.UntilAsync(() => rig.Panel.ActiveLayer == 1 && rig.Find("add-mask-inc") is not null);
        rig.Press("add-mask-inc");
        await rig.Apps.UntilAsync(() => rig.Find("ag/layer/1/mask/inc/0") is not null);
        await rig.FramesAsync();

        // Type into pattern #0 and delete it: the text has nowhere to go, so only the deletion is written.
        var (writes, undo) = (rig.Writes, rig.Apps.Undo.Depth);
        await rig.TypeAsync("ag/layer/1/mask/inc/0", "Spine*");
        rig.Press("rm-mask-inc:0");
        await rig.Apps.UntilAsync(() => rig.Graph().Layers[0].Mask is null);
        await rig.Apps.SettleAsync();

        Assert.Equal(writes + 1, rig.Writes);
        Assert.Equal(undo + 1, rig.Apps.Undo.Depth);
        Assert.Null(rig.Graph().Layers[0].Mask);
    }

    [Fact]
    public async Task AClipIsPickedAtItsFieldAndNoneTakesTheProjectsFirst()
    {
        const string run = "anims/run.anim";
        await using var rig = await Rig.OpenAsync(AnimGraphModel.DefaultGraph(Idle));
        rig.Apps.Files.SetText(run, "duration = 1.0\n");
        rig.Apps.Files.NotifyChanged(run);
        await rig.Apps.UntilAsync(() => rig.Apps.Assets.IdOf(run) is not null);
        var clip = rig.Apps.Assets.RefOf(AnimGraphModel.ClipKind, run);
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" });
        await rig.Apps.UntilAsync(() => rig.Find("ag/state/0/run/clip") is not null);
        var before = rig.Graph().States[1].Clip;
        Assert.NotEqual(clip, before);

        async Task PickAsync(string? choice, string? makes)
        {
            rig.Apps.Services.OnQuickPick = asked =>
            {
                var spec = (QuickPickSpec<string?>)asked;
                Assert.NotNull(rig.Apps.Tree.FindLayout(spec.Anchor!));
                return (true, Assert.Single(spec.Items, i => i.Value == choice).Value);
            };
            rig.Apps.Click(rig.Apps.Tree.PaintList.Single(static n => n.Id.EndsWith("/ag/state/0/run/clip/control/asset", StringComparison.Ordinal)).Id);
            await rig.Apps.UntilAsync(() => rig.Graph().States[1].Clip == makes);
        }
        await PickAsync(clip, clip);
        await PickAsync(null, before);
    }

    [Fact]
    public async Task AClipFieldWithTheFocusTakesThePastedPathOfAClipAndSaysWhenThereIsNone()
    {
        const string run = "anims/run.anim";
        await using var rig = await Rig.OpenAsync(AnimGraphModel.DefaultGraph(Idle));
        rig.Apps.Files.SetText(run, "duration = 1.0\n");
        rig.Apps.Files.NotifyChanged(run);
        await rig.Apps.UntilAsync(() => rig.Apps.Assets.IdOf(run) is not null);
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" });
        await rig.Apps.UntilAsync(() => rig.Find("ag/state/0/run/clip") is not null);
        var before = rig.Graph().States[1].Clip;
        void Paste(string text) => rig.Apps.Run(() =>
        {
            rig.Apps.Surface!.Copy(text);
            rig.Apps.Surface.Focus(rig.Apps.Tree.PaintList.Single(static n => n.Id.EndsWith("/ag/state/0/run/clip/control/asset", StringComparison.Ordinal)).Id);
        });

        Paste("anims/nothing.anim");
        rig.Apps.Key("v", InputModifier.Control);
        await rig.Apps.UntilAsync(() => rig.Apps.Services.Statuses.Count > 0);
        Assert.Equal("That isn't an Animation Clip of this project", rig.Apps.Services.Statuses[^1]);
        Assert.Equal(before, rig.Graph().States[1].Clip);

        Paste(run);
        rig.Apps.Key("v", InputModifier.Control);
        await rig.Apps.UntilAsync(() => rig.Graph().States[1].Clip == rig.Apps.Assets.RefOf(AnimGraphModel.ClipKind, run));
        await rig.UndoAsync();
        Assert.Equal(before, rig.Graph().States[1].Clip);
    }

    [Theory]
    [InlineData("add-state", """{ "name": "jump" }""")]
    [InlineData("add-transition", """{ "from": "run", "to": "run" }""")]
    [InlineData("delete", """{ "transition": 0 }""")]
    [InlineData("delete", """{ "states": ["run"] }""")]
    [InlineData("delete", "{}")]
    [InlineData("set-default-state", """{ "state": "run" }""")]
    public async Task ACommandWhoseWriteFailsFailsAndChangesNothing(string command, string args)
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.DefaultGraph(Idle));
        var idle = rig.Graph().States[0].Name;
        await rig.RunAsync("animgraph.add-transition", new JsonObject { ["from"] = AnimGraphModel.AnyStateId, ["to"] = idle });
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run" });
        var (before, undo) = (rig.Apps.Text(Hero), rig.Apps.Undo.Depth);

        rig.Apps.Refused = "asset.write";
        var refused = await rig.Apps.TryAsync($"animgraph.{command}", JsonNode.Parse(args)!.AsObject());

        Assert.False(refused.Ok);
        Assert.Contains("Refused by the App.", refused.Message, StringComparison.Ordinal);
        Assert.Equal((before, undo), (rig.Apps.Text(Hero), rig.Apps.Undo.Depth));
    }

    [Fact]
    public async Task AStateWithAReferenceToAnotherKindIsRefusedAndNothingIsWritten()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.DefaultGraph(Idle));
        var before = rig.Apps.Text(Hero);

        var refused = await rig.Apps.TryAsync("animgraph.add-state", new JsonObject { ["name"] = "hit", ["clip"] = "icicle.texture:hero.png" });
        Assert.Contains("icicle.animationClip", refused.Message, StringComparison.Ordinal);

        await rig.Apps.SettleAsync();
        Assert.Equal((0, false, before), (rig.Writes, rig.Apps.Undo.CanUndo, rig.Apps.Text(Hero)));
    }

    private static UiNode? FindNode(UiNode root, string key) =>
        string.Equals(root.Key, key, StringComparison.Ordinal)
            ? root
            : root.Children?.Select(c => FindNode(c, key)).FirstOrDefault(static found => found is not null);

    [Fact]
    public async Task AnimGraphNumberFieldsReportAValueThatOverflowsFloatAndWriteNothing()
    {
        var (graph, _) = AnimGraphModel.WithAddedParameter(AnimGraphModel.DefaultGraph(Idle), "speed", AnimationParameterType.Float, 0.5f);
        await using var rig = await Rig.OpenAsync(AnimGraphModel.WithAddedState(graph, 0, "run").Graph);
        await rig.RunAsync("animgraph.add-transition", new JsonObject { ["from"] = "idle", ["to"] = "run" });
        await rig.FramesAsync();
        rig.Press("add-cond");
        await rig.Apps.UntilAsync(() => rig.Graph().Transitions[0].Conditions.Count == 1);
        await rig.FramesAsync();
        var (before, writes, undo) = (rig.Apps.Text(Hero), rig.Writes, rig.Apps.Undo.Position);

        // 1e39 is a finite double that becomes infinity as a float.
        await rig.TypeAsync("ag/param/speed/def", "1e39");
        rig.Apps.Key("Enter");
        await rig.Apps.UntilAsync(() => rig.Apps.Toasts.Count == 1);
        await rig.FramesAsync();
        await rig.TypeAsync("ag/trans/0/0/cond/0/val", "1e39");
        rig.Apps.Key("Enter");
        await rig.Apps.UntilAsync(() => rig.Apps.Toasts.Count == 2);

        Assert.All(rig.Apps.Toasts, static t => Assert.Equal(ToastKind.Error, t.Kind));
        await rig.Apps.SettleAsync();
        Assert.Equal(writes, rig.Writes);
        Assert.Equal(undo, rig.Apps.Undo.Position);
        Assert.Equal(before, rig.Apps.Text(Hero));
    }

    [Fact]
    public async Task TabOnTheCanvasAsksForAStateToAdd()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.DefaultGraph(Idle));
        rig.Apps.Services.OnQuickPick = static _ => (true, "1d");
        rig.Apps.Surface!.Focus(rig.Find("animgraph-canvas")!.Id);

        rig.Apps.Key("Tab");
        await rig.Apps.UntilAsync(() => rig.Graph().States.Count == 2);

        Assert.Equal(rig.Find("animgraph-canvas")!.Id, rig.Apps.Surface.State.FocusedId);
    }

    [Fact]
    public async Task OpeningAnotherGraphCommitsTheNameTypedForTheFirst()
    {
        await using var rig = await Rig.OpenAsync(AnimGraphModel.DefaultGraph(Idle), AnimGraphModel.DefaultGraph(Idle));
        await rig.RunAsync("animgraph.add-state", new JsonObject { ["name"] = "run", ["kind"] = "clip" });
        await rig.FramesAsync();

        await rig.TypeAsync("ag/state/0/run/name", "sprint");
        await rig.RunAsync("animgraph.open", new JsonObject { ["path"] = Other });
        await rig.Apps.UntilAsync(() => rig.Graph().States.Any(static s => s.Name == "sprint"));

        Assert.DoesNotContain(rig.Graph(Other).States, static s => s.Name == "sprint");
    }

    /// <summary>The Animation Graph Panel over the graphs of a Project.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly CorePanelTestHarness.MemoryLayoutStore _store = new();

        public RealAppRig Apps { get; }
        public AnimGraphPanel Panel { get; }
        public Action Rebuild { get; set; } = static () => { };
        public int Writes => Apps.Sent("asset.write").Count;
        /// <summary>The Entities whose controller was read in the Play App.</summary>
        public IReadOnlyList<string> RuntimeReads =>
            [.. Apps.Sent("animation.controller_state", "play").Select(static p => p["entity"]!.GetValue<string>())];

        private Rig(Dictionary<string, AnimationGraphData> graphs, (double, double) window)
        {
            var files = graphs.ToDictionary(static g => g.Key, static g => AnimGraphModel.ToToml(g.Value));
            files["anims/idle.anim"] = "duration = 1.0\n";
            Apps = new RealAppRig(files) { Window = window };
            Panel = new AnimGraphPanel(new AnimGraphOptions(
                Main: Apps.Main,
                Assets: Apps.Assets,
                Fields: new EditorFields(new FieldsOptions(() => Panel!.Invalidate(), () => Apps.Surface)),
                Menus: Apps.Menus,
                Surface: () => Apps.Surface,
                Run: (id, src) => Apps.Run(() => _ = Apps.Registry.RunAsync(id, null, src, interactive: true)),
                Status: Apps.Services.Status,
                Toast: Apps.Services.Toast,
                Rebuild: () => Rebuild(),
                Now: () => Apps.Now,
                Store: () => _store,
                Selection: () => Apps.Selection.Current,
                Play: Apps.Play));
        }

        /// <param name="controllers">Entities of both Apps that the graph <c>hero</c> animates.</param>
        /// <param name="stored">What the file of the layouts holds.</param>
        public static async Task<Rig> StartAsync(
            Dictionary<string, AnimationGraphData> graphs, string[]? controllers = null, string? stored = null, (double, double)? window = null)
        {
            var rig = new Rig(graphs, window ?? (1100, 640));
            rig._store.Text = stored;
            await rig.Apps.StartAsync();
            foreach (var entity in controllers ?? [])
            {
                foreach (var app in new[] { rig.Apps.Main, rig.Apps.Game })
                {
                    await RealAppRig.SpawnAsync(app, entity, new JsonObject
                    {
                        ["icicle.AnimationController"] = new JsonObject { ["graph"] = $"{AnimGraphModel.GraphKind}:{Hero}" },
                    });
                }
            }
            rig.Apps.Show((PanelIds.AnimGraph, rig.Panel));
            await rig.FramesAsync();
            return rig;
        }

        /// <summary>Opens <paramref name="hero"/>, the graph of a Project that may have an <paramref name="other"/> one.</summary>
        public static async Task<Rig> OpenAsync(AnimationGraphData hero, AnimationGraphData? other = null)
        {
            var graphs = new Dictionary<string, AnimationGraphData> { [Hero] = hero };
            if (other is not null) graphs[Other] = other;
            var rig = await StartAsync(graphs);
            await rig.RunAsync("animgraph.open", new JsonObject { ["path"] = Hero });
            await rig.Apps.UntilAsync(() => rig.Find("node:idle") is not null);
            await rig.FramesAsync();
            return rig;
        }

        public LaidOutUiNode? Find(string key) => Apps.Tree.FindKey(key);
        public AnimationGraphData Graph(string path = Hero) => AnimGraphModel.ParseToml(Apps.Text(path), path);
        public Dictionary<string, Dictionary<string, AnimVec2>> Places(string path) =>
            AnimGraphModel.ReadLayout(TomlCodec.Parse(_store.Text!)[path] as JsonObject).Places;
        public Task<JsonNode?> RunAsync(string command, JsonObject? args = null) => Apps.RunAsync(command, args);
        public void Select(string id) => Apps.Selection.Set([id], id);

        public async Task FramesAsync()
        {
            for (var i = 0; i < 3; i++) await Apps.FrameAsync();
        }

        public async Task MoveAsync(string state, int x, int y)
        {
            await RunAsync("animgraph.move-node", new JsonObject { ["state"] = state, ["x"] = x, ["y"] = y });
            await FramesAsync();
        }

        public Task NameAsync(string state, FieldPhase phase, string name) =>
            Apps.DoAsync(() => Panel.EditStateNameAsync(0, "base", state, new FieldEdit<string>(phase, _ => name)));

        public async Task UndoAsync()
        {
            await Apps.DoAsync(() => Apps.Undo.UndoAsync());
            await FramesAsync();
        }

        public async Task RedoAsync()
        {
            await Apps.DoAsync(() => Apps.Undo.RedoAsync());
            await FramesAsync();
        }

        /// <summary>Clicks a button that may be scrolled out of view.</summary>
        public void Press(string key) => Apps.Run(() => Find(key)!.Node.OnClick!(default!));

        /// <summary>Opens the field under <paramref name="key"/> for editing and types over what it holds.</summary>
        public async Task TypeAsync(string key, string text)
        {
            var field = Find(key)!.Id;
            Apps.Run(() => Apps.Surface!.Focus(
                Apps.Tree.PaintList.First(n => n.Node.Role == UiRole.Textbox && n.Id.StartsWith(field + "/", StringComparison.Ordinal)).Id));
            // A number opens on Enter; a text field has nothing to commit yet.
            Apps.Key("Enter");
            await FramesAsync();
            Apps.Key("a", InputModifier.Control);
            Apps.Type(text);
            await FramesAsync();
        }

        public ValueTask DisposeAsync() => Apps.DisposeAsync();
    }
}
