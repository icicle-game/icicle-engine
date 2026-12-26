using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class AnimationGraphTests
{
    private static App CreateApp(AppMode mode = AppMode.Play, MemoryAssetSource? source = null, params PluginDefinition[] extraPlugins)
    {
        var plugins = new List<PluginRef>
        {
            TransformPlugin.Instance,
            AnimationPlugin.Instance,
            InspectionPlugin.Instance,
        };
        if (source is not null)
            plugins.Add(new PluginDefinition("test.assets", register: [source]));
        foreach (var p in extraPlugins) plugins.Add(p);
        return App.Create(new AppOptions(Plugins: plugins, Mode: mode));
    }

    [Fact]
    public void AnimGraphTomlRoundtripsSingleClip1DAnd2DBlendTreesAndTransitions()
    {
        var toml = """
            id = "a1b2c3d4e5"
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "speed"
            type = "float"
            default = 0.25

            [[parameters]]
            name = "crouch"
            type = "bool"
            default = true

            [[parameters]]
            name = "jump"
            type = "trigger"

            [[parameters]]
            name = "moveX"
            type = "float"

            [[parameters]]
            name = "moveY"
            type = "float"

            [[states]]
            name = "idle"
            clip = "anims/idle.anim"
            speed = 1.0
            mode = "loop"

            [[states]]
            name = "locomotion"
            blendType = "1d"
            param = "speed"
            mode = "loop"
            speed = 1.25

            [[states.children]]
            clip = "icicle.animationClip:anims/walk.anim"
            threshold = 0.0
            speed = 1.0

            [[states.children]]
            clip = "anims/run.anim"
            threshold = 1.0
            speed = 1.5

            [[states]]
            name = "strafe"
            blendType = "2d"
            paramX = "moveX"
            paramY = "moveY"
            mode = "clamp"

            [[states.children]]
            clip = "anims/fwd.anim"
            x = 0.0
            y = 1.0

            [[states.children]]
            clip = "anims/right.anim"
            x = 1.0
            y = 0.0

            [[transitions]]
            from = "idle"
            to = "locomotion"
            duration = 0.25
            exitTime = 0.5
            conditions = [
              { param = "speed", op = "gt", value = 0.1 },
              { param = "crouch", op = "eq", value = false },
            ]

            [[transitions]]
            from = "*"
            to = "strafe"
            duration = 0.1
            conditions = [
              { param = "jump", op = "set" },
            ]
            """;

        var parsed = AnimationGraphCodec.FromToml(toml, "test.animgraph");
        Assert.Equal("idle", parsed.DefaultState);
        Assert.Equal(5, parsed.Parameters.Count);
        Assert.Equal(AnimationParameterType.Float, parsed.Parameters[0].Type);
        Assert.Equal(0.25f, parsed.Parameters[0].DefaultValue, 4);
        Assert.Equal(AnimationParameterType.Bool, parsed.Parameters[1].Type);
        Assert.Equal(1f, parsed.Parameters[1].DefaultValue, 4);
        Assert.Equal(AnimationParameterType.Trigger, parsed.Parameters[2].Type);
        Assert.Equal(0f, parsed.Parameters[2].DefaultValue, 4);

        Assert.Equal(3, parsed.States.Count);
        Assert.Equal(AnimationStateKind.Clip, parsed.States[0].Kind);
        Assert.Equal("icicle.animationClip:anims/idle.anim", parsed.States[0].Clip);
        Assert.Equal(AnimationStateKind.Blend1D, parsed.States[1].Kind);
        Assert.Equal("speed", parsed.States[1].Param);
        Assert.Equal(2, parsed.States[1].Children.Count);
        Assert.Equal(AnimationStateKind.Blend2D, parsed.States[2].Kind);
        Assert.Equal("moveX", parsed.States[2].ParamX);
        Assert.Equal("moveY", parsed.States[2].ParamY);
        Assert.Equal(AnimationStateMode.Clamp, parsed.States[2].Mode);

        Assert.Equal(2, parsed.Transitions.Count);
        Assert.Equal("idle", parsed.Transitions[0].From);
        Assert.Equal("locomotion", parsed.Transitions[0].To);
        Assert.Equal(0.25f, parsed.Transitions[0].Duration, 4);
        Assert.Equal(0.5f, parsed.Transitions[0].ExitTime);
        Assert.Equal("*", parsed.Transitions[1].From);
        Assert.Equal(AnimationConditionOp.Set, parsed.Transitions[1].Conditions[0].Op);

        var emitted = AnimationGraphCodec.ToToml(parsed);
        var reparsed = AnimationGraphCodec.FromToml(emitted, "roundtrip.animgraph");
        Assert.Equal(parsed.DefaultState, reparsed.DefaultState);
        Assert.Equal(parsed.Parameters.Count, reparsed.Parameters.Count);
        Assert.Equal(parsed.States.Count, reparsed.States.Count);
        Assert.Equal(parsed.Transitions.Count, reparsed.Transitions.Count);
        Assert.Equal(emitted, AnimationGraphCodec.ToToml(reparsed));
    }

    [Theory]
    [InlineData("format = \"icicle.animationGraph@2\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"")]
    [InlineData("format = \"icicle.animationGraph@1\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"missing\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[states]]\nname = \"idle\"\nclip = \"b.anim\"")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"*\"\nclip = \"a.anim\"")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[parameters]]\nname = \"p\"\ntype = \"float\"\n[[parameters]]\nname = \"p\"\ntype = \"bool\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"icicle.texture:foo.png\"")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[transitions]]\nfrom = \"idle\"\nto = \"nope\"\nduration = 0.2")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[transitions]]\nfrom = \"nope\"\nto = \"idle\"\nduration = 0.2")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[transitions]]\nfrom = \"idle\"\nto = \"idle\"\nduration = -0.1")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[transitions]]\nfrom = \"idle\"\nto = \"idle\"\nexitTime = 1.5")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"blend\"\n[[states]]\nname = \"blend\"\nblendType = \"1d\"\nparam = \"missing\"\n[[states.children]]\nclip = \"a.anim\"\nthreshold = 0.0")]
    [InlineData("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[transitions]]\nfrom = \"idle\"\nto = \"idle\"\nconditions = [{ param = \"missing\", op = \"gt\", value = 0.5 }]")]
    public void AnimGraphFromTomlRejectsInvalidGraphsFailClosed(string invalidToml)
    {
        Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml(invalidToml, "bad.animgraph"));
    }

    [Fact]
    public void AnimGraphRejectsMoreThanEightParameters()
    {
        var sb = new StringBuilder();
        sb.AppendLine("format = \"icicle.animationGraph@1\"");
        sb.AppendLine("defaultState = \"idle\"");
        for (var i = 0; i < 9; i++)
            sb.AppendLine($"[[parameters]]\nname = \"p{i}\"\ntype = \"float\"");
        sb.AppendLine("[[states]]\nname = \"idle\"\nclip = \"a.anim\"");

        Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml(sb.ToString(), "too-many.animgraph"));
    }

    [Theory]
    [InlineData(AnimationParameterType.Trigger, AnimationConditionOp.Gt, 0f, AnimationConditionOp.Set, 1f)]
    [InlineData(AnimationParameterType.Trigger, AnimationConditionOp.Eq, 0f, AnimationConditionOp.Set, 1f)]
    [InlineData(AnimationParameterType.Bool, AnimationConditionOp.Eq, 1f, AnimationConditionOp.Eq, 1f)]
    [InlineData(AnimationParameterType.Bool, AnimationConditionOp.Neq, 0f, AnimationConditionOp.Neq, 0f)]
    [InlineData(AnimationParameterType.Bool, AnimationConditionOp.Gt, 0.5f, AnimationConditionOp.Eq, 1f)]
    [InlineData(AnimationParameterType.Bool, AnimationConditionOp.Gte, 0.5f, AnimationConditionOp.Eq, 1f)]
    [InlineData(AnimationParameterType.Bool, AnimationConditionOp.Lt, 0.5f, AnimationConditionOp.Eq, 1f)]
    [InlineData(AnimationParameterType.Bool, AnimationConditionOp.Lte, 0f, AnimationConditionOp.Eq, 0f)]
    [InlineData(AnimationParameterType.Bool, AnimationConditionOp.Set, 1f, AnimationConditionOp.Eq, 1f)]
    [InlineData(AnimationParameterType.Float, AnimationConditionOp.Set, 1f, AnimationConditionOp.Gt, 1f)]
    [InlineData(AnimationParameterType.Float, AnimationConditionOp.Lte, 0.25f, AnimationConditionOp.Lte, 0.25f)]
    public void NormalizeConditionFitsOpAndValueToTheParameterType(
        AnimationParameterType type, AnimationConditionOp op, float value, AnimationConditionOp expectedOp, float expectedValue)
    {
        var normalized = AnimationGraphCodec.NormalizeCondition(new AnimationConditionData("p", op, value), type);

        Assert.Equal(new AnimationConditionData("p", expectedOp, expectedValue), normalized);
    }

    [Theory]
    [InlineData(AnimationParameterType.Float, float.NaN)]
    [InlineData(AnimationParameterType.Float, float.PositiveInfinity)]
    [InlineData(AnimationParameterType.Bool, float.NegativeInfinity)]
    [InlineData(AnimationParameterType.Trigger, float.NaN)]
    public void NormalizeParameterValueRejectsNonFiniteValues(AnimationParameterType type, float value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AnimationGraphCodec.NormalizeParameterValue(type, value));
    }

    [Theory]
    [InlineData("bool", "", "op = \"gt\", value = 1")]
    [InlineData("trigger", "", "op = \"eq\", value = 0")]
    [InlineData("trigger", "", "op = \"set\", value = false")]
    [InlineData("float", "", "op = \"set\"")]
    [InlineData("bool", "", "op = \"eq\", value = 0.5")]
    [InlineData("bool", "default = 0.5", "op = \"eq\", value = 1")]
    public void LoadingRejectsConditionsThatNormalizeConditionWouldRewrite(string type, string defaultLine, string condition)
    {
        var ex = Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml($$"""
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "grounded"
            type = "{{type}}"
            {{defaultLine}}

            [[states]]
            name = "idle"
            clip = "a.anim"

            [[transitions]]
            from = "idle"
            to = "idle"
            conditions = [{ param = "grounded", {{condition}} }]
            """, "loose.animgraph"));

        Assert.Contains("loose.animgraph", ex.Message, StringComparison.Ordinal);
        Assert.Contains("\"grounded\"", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("anims/idle.anim", "icicle.animationClip:anims/idle.anim")]
    [InlineData("  anims/idle.anim ", "icicle.animationClip:anims/idle.anim")]
    [InlineData("icicle.animationClip:anims/idle.anim", "icicle.animationClip:anims/idle.anim")]
    [InlineData("icicle.animationClip:models/hero.glb#run", "icicle.animationClip:models/hero.glb#run")]
    public void NormalizeClipRefPrefixesBarePathsWithTheClipKind(string raw, string expected)
    {
        Assert.Equal(expected, AnimationGraphCodec.NormalizeClipRef(raw, "g.animgraph"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("icicle.texture:foo.png")]
    public void NormalizeClipRefRejectsEmptyAndOtherKindReferences(string? raw)
    {
        Assert.Throws<FormatException>(() => AnimationGraphCodec.NormalizeClipRef(raw, "g.animgraph"));
    }

    [Theory]
    [InlineData("icicle.animationClip:")]
    [InlineData("../idle.anim")]
    [InlineData("/anims/idle.anim")]
    public void NormalizeClipRefRejectsAMalformedAssetPathNamingTheFileAndTheReference(string raw)
    {
        var ex = Assert.Throws<FormatException>(() => AnimationGraphCodec.NormalizeClipRef(raw, "g.animgraph"));
        Assert.Contains("\"g.animgraph\"", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"\"{raw}\"", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AssetStoreLoadsAnimGraphAndPreloadsReferencedClips()
    {
        var targetId = AnimationCodec.TargetId("Node");
        var clipA = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f], AnimationInterpolation.Linear)],
            Duration: 1f);
        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[states]]
            name = "idle"
            clip = "anims/idle.anim"
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/idle.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clipA)),
            ["anims/hero.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();

        Assert.Equal(".animgraph", AssetSuffixes.AnimGraph);
        var graphHandle = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/hero.animgraph");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var graph = app.Assets.GetData<AnimationGraph>(graphHandle);
        Assert.NotNull(graph);
        Assert.Equal(0, graph.DefaultStateIndex);
        Assert.Single(graph.States);
        Assert.True(graph.States[0].ClipHandle != 0u);
        Assert.NotNull(app.Assets.GetData<AnimationClip>(graph.States[0].ClipHandle));
    }

    private static ComponentDefinition CreateLevelComponent() =>
        ComponentDefinition.Define(
            "game.Level",
            ComponentSchema.Create(("value", FieldSchema.F32.Default(0f).Animatable())));

    private static byte[] ConstantClipBytes(uint targetId, float value, float duration = 1f) =>
        Encoding.UTF8.GetBytes(AnimationCodec.ToToml(new AnimationClipData(
            [new AnimationChannelData(targetId, "game.Level.value", [0f, duration], [value, value], AnimationInterpolation.Linear)],
            Duration: duration)));

    [Fact]
    public async Task AnimationControllerEvaluatesConditionsTriggersExitTimeCrossfadeAndAnyState()
    {
        var levelComp = CreateLevelComponent();
        var targetId = AnimationCodec.TargetId("Part");
        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "speed"
            type = "float"
            default = 0.0

            [[parameters]]
            name = "jump"
            type = "trigger"

            [[parameters]]
            name = "hurt"
            type = "trigger"

            [[states]]
            name = "idle"
            clip = "anims/idle.anim"
            mode = "loop"

            [[states]]
            name = "run"
            clip = "anims/run.anim"
            mode = "loop"

            [[states]]
            name = "jump"
            clip = "anims/jump.anim"
            mode = "once"

            [[states]]
            name = "hurt"
            clip = "anims/hurt.anim"
            mode = "once"

            [[transitions]]
            from = "idle"
            to = "run"
            duration = 1.0
            conditions = [{ param = "speed", op = "gt", value = 0.5 }]

            [[transitions]]
            from = "run"
            to = "jump"
            duration = 0.0
            conditions = [{ param = "jump", op = "set" }]

            [[transitions]]
            from = "jump"
            to = "idle"
            duration = 0.0
            exitTime = 0.8

            [[transitions]]
            from = "*"
            to = "hurt"
            duration = 0.0
            conditions = [{ param = "hurt", op = "set" }]
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/idle.anim"] = ConstantClipBytes(targetId, 10f, 1f),
            ["anims/run.anim"] = ConstantClipBytes(targetId, 20f, 1f),
            ["anims/jump.anim"] = ConstantClipBytes(targetId, 30f, 1f),
            ["anims/hurt.anim"] = ConstantClipBytes(targetId, 99f, 1f),
            ["anims/hero.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem, new PluginDefinition("game.level", register: [levelComp]));
        await app.StartAsync();

        var graphHandle = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/hero.animgraph");
        await app.Assets.SettledAsync();

        // Spawning AnimationController automatically adds RequiredComponent AnimationPlayer.
        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", graphHandle)));
        Assert.NotNull(app.World.Get(root, AnimationComponents.AnimationPlayer));

        var part = app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", targetId)),
            levelComp.Init(("value", 0f)));

        // Step 1 initializes defaultState = "idle" (value 10).
        app.Step(0.1);
        Assert.Equal(10f, (float)app.World.Get(part, levelComp)!["value"]!, 2);
        var ctrl = app.World.Get(root, AnimationComponents.AnimationController)!;
        Assert.Equal(0, (int)ctrl["stateIndex"]!);
        Assert.Equal(-1, (int)ctrl["nextStateIndex"]!);

        // Set speed = 1.0 -> smooth crossfade idle(10) -> run(20) over 1.0s.
        app.World.Insert(root, AnimationComponents.AnimationController.Init(
            ("graph", graphHandle),
            ("stateIndex", 0),
            ("nextStateIndex", -1),
            ("stateTime", (float)ctrl["stateTime"]!),
            ("param0", 1.0f)));

        // Halfway through 1.0s crossfade: exact 50/50 blend => 15.0.
        app.Step(0.5);
        Assert.Equal(15f, (float)app.World.Get(part, levelComp)!["value"]!, 2);
        ctrl = app.World.Get(root, AnimationComponents.AnimationController)!;
        Assert.Equal(0, (int)ctrl["stateIndex"]!);
        Assert.Equal(1, (int)ctrl["nextStateIndex"]!);

        // Finish crossfade -> settled at run (20.0).
        app.Step(0.5);
        Assert.Equal(20f, (float)app.World.Get(part, levelComp)!["value"]!, 2);
        ctrl = app.World.Get(root, AnimationComponents.AnimationController)!;
        Assert.Equal(1, (int)ctrl["stateIndex"]!);
        Assert.Equal(-1, (int)ctrl["nextStateIndex"]!);

        // Fire trigger "jump" (param1 = 1) -> immediate switch to jump (30.0) & trigger auto-consumed!
        ctrl["param1"] = 1f;
        app.World.Insert(root, AnimationComponents.AnimationController, ctrl);
        app.Step(0.4);
        Assert.Equal(30f, (float)app.World.Get(part, levelComp)!["value"]!, 2);
        ctrl = app.World.Get(root, AnimationComponents.AnimationController)!;
        Assert.Equal(2, (int)ctrl["stateIndex"]!);
        Assert.Equal(0f, (float)ctrl["param1"]!, 4); // trigger consumed

        // Still below exitTime 0.8 (stateTime == 0.4 -> advances to 0.7 -> still jump).
        app.Step(0.3);
        Assert.Equal(2, (int)app.World.Get(root, AnimationComponents.AnimationController)!["stateIndex"]!);
        Assert.Equal(30f, (float)app.World.Get(part, levelComp)!["value"]!, 2);

        // Next step crosses 0.8 (stateTime reaches 0.9), and following step sees stateTime >= 0.8 -> exits to idle!
        app.Step(0.2);
        app.Step(0.1);
        Assert.Equal(0, (int)app.World.Get(root, AnimationComponents.AnimationController)!["stateIndex"]!);
        Assert.Equal(10f, (float)app.World.Get(part, levelComp)!["value"]!, 2);

        // Any-state "*" transition fires from idle on "hurt" trigger (param2 = 1) and consumes trigger.
        ctrl = app.World.Get(root, AnimationComponents.AnimationController)!;
        ctrl["param0"] = 0f;
        ctrl["param2"] = 1f;
        app.World.Insert(root, AnimationComponents.AnimationController, ctrl);
        app.Step(0.1);
        ctrl = app.World.Get(root, AnimationComponents.AnimationController)!;
        Assert.Equal(3, (int)ctrl["stateIndex"]!);
        Assert.Equal(0f, (float)ctrl["param2"]!, 4);
        Assert.Equal(99f, (float)app.World.Get(part, levelComp)!["value"]!, 2);
    }

    [Fact]
    public async Task AnimationControllerSkipsInEditModeAndHonorsEnabledFlag()
    {
        var levelComp = CreateLevelComponent();
        var targetId = AnimationCodec.TargetId("Part");
        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"
            [[states]]
            name = "idle"
            clip = "anims/idle.anim"
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/idle.anim"] = ConstantClipBytes(targetId, 42f, 1f),
            ["anims/hero.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var editApp = CreateApp(AppMode.Edit, mem, new PluginDefinition("game.level", register: [levelComp]));
        await editApp.StartAsync();
        var ghEdit = editApp.Assets.Load($"{AnimationGraphCodec.KindId}:anims/hero.animgraph");
        await editApp.Assets.SettledAsync();
        var rootEdit = editApp.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", ghEdit)));
        editApp.Step(0.1);
        Assert.Equal(-1, (int)editApp.World.Get(rootEdit, AnimationComponents.AnimationController)!["stateIndex"]!);

        await using var playApp = CreateApp(AppMode.Play, mem, new PluginDefinition("game.level", register: [levelComp]));
        await playApp.StartAsync();
        var ghPlay = playApp.Assets.Load($"{AnimationGraphCodec.KindId}:anims/hero.animgraph");
        await playApp.Assets.SettledAsync();
        var rootPlay = playApp.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", ghPlay), ("enabled", 0u)));
        playApp.Step(0.1);
        Assert.Equal(-1, (int)playApp.World.Get(rootPlay, AnimationComponents.AnimationController)!["stateIndex"]!);
    }

    [Fact]
    public async Task BlendTree1DInterpolatesLinearlyClampsEndsAndCrossfadesBetweenBlendTrees()
    {
        var levelComp = CreateLevelComponent();
        var targetId = AnimationCodec.TargetId("Part");
        // Intentionally out-of-order thresholds to verify deterministic sorting.
        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "locomotion"

            [[parameters]]
            name = "speed"
            type = "float"

            [[parameters]]
            name = "crouch"
            type = "bool"

            [[states]]
            name = "locomotion"
            blendType = "1d"
            param = "speed"

            [[states.children]]
            clip = "anims/sprint.anim"
            threshold = 3.0

            [[states.children]]
            clip = "anims/idle.anim"
            threshold = 0.0

            [[states.children]]
            clip = "anims/run.anim"
            threshold = 1.0

            [[states]]
            name = "crouchTree"
            blendType = "1d"
            param = "speed"

            [[states.children]]
            clip = "anims/cwalk.anim"
            threshold = 0.0

            [[states.children]]
            clip = "anims/crun.anim"
            threshold = 1.0

            [[transitions]]
            from = "locomotion"
            to = "crouchTree"
            duration = 1.0
            conditions = [{ param = "crouch", op = "eq", value = true }]
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/idle.anim"] = ConstantClipBytes(targetId, 0f),
            ["anims/run.anim"] = ConstantClipBytes(targetId, 10f),
            ["anims/sprint.anim"] = ConstantClipBytes(targetId, 30f),
            ["anims/cwalk.anim"] = ConstantClipBytes(targetId, 50f),
            ["anims/crun.anim"] = ConstantClipBytes(targetId, 70f),
            ["anims/blend1d.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem, new PluginDefinition("game.level", register: [levelComp]));
        await app.StartAsync();

        var graphHandle = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/blend1d.animgraph");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", graphHandle), ("param0", -1f)));
        var part = app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", targetId)),
            levelComp.Init(("value", -99f)));

        void SetParams(float speed, float crouch)
        {
            var c = app.World.Get(root, AnimationComponents.AnimationController)!;
            c["param0"] = speed;
            c["param1"] = crouch;
            app.World.Insert(root, AnimationComponents.AnimationController, c);
        }

        // Below min threshold (-1.0) clamps to idle (0.0).
        app.Step(0.05);
        Assert.Equal(0f, (float)app.World.Get(part, levelComp)!["value"]!, 3);

        // Midpoint speed = 0.5 => 0.5*0 + 0.5*10 = 5.0.
        SetParams(0.5f, 0f);
        app.Step(0.05);
        Assert.Equal(5f, (float)app.World.Get(part, levelComp)!["value"]!, 3);

        // speed = 1.5 (25% between 1.0 and 3.0) => 0.75*10 + 0.25*30 = 15.0.
        SetParams(1.5f, 0f);
        app.Step(0.05);
        Assert.Equal(15f, (float)app.World.Get(part, levelComp)!["value"]!, 3);

        // Above max threshold (10.0) clamps to sprint (30.0).
        SetParams(10f, 0f);
        app.Step(0.05);
        Assert.Equal(30f, (float)app.World.Get(part, levelComp)!["value"]!, 3);

        // BlendTree-to-BlendTree crossfade at speed = 0.5 (locomotion=5.0 -> crouchTree=60.0) over 1.0s.
        SetParams(0.5f, 1f);
        app.Step(0.5);
        var player = AnimationSlots.Player(app.World, root);
        Assert.Equal(1f, player.Weight(0) + player.Weight(1) + player.Weight(2) + player.Weight(3), 4);
        Assert.Equal(32.5f, (float)app.World.Get(part, levelComp)!["value"]!, 2);

        // Complete transition => crouchTree (60.0).
        app.Step(0.5);
        Assert.Equal(60f, (float)app.World.Get(part, levelComp)!["value"]!, 2);
        Assert.Equal(1, (int)app.World.Get(root, AnimationComponents.AnimationController)!["stateIndex"]!);
    }

    [Fact]
    public async Task BlendTree2DComputesDeterministicNormalizedTopKWeightsAcrossQuadrants()
    {
        var levelComp = CreateLevelComponent();
        var targetId = AnimationCodec.TargetId("Part");
        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "strafe"

            [[parameters]]
            name = "x"
            type = "float"

            [[parameters]]
            name = "y"
            type = "float"

            [[states]]
            name = "strafe"
            blendType = "2d"
            paramX = "x"
            paramY = "y"

            [[states.children]]
            clip = "anims/north.anim"
            x = 0.0
            y = 1.0

            [[states.children]]
            clip = "anims/east.anim"
            x = 1.0
            y = 0.0

            [[states.children]]
            clip = "anims/south.anim"
            x = 0.0
            y = -1.0

            [[states.children]]
            clip = "anims/west.anim"
            x = -1.0
            y = 0.0

            [[states.children]]
            clip = "anims/far.anim"
            x = 2.0
            y = 2.0
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/north.anim"] = ConstantClipBytes(targetId, 10f),
            ["anims/east.anim"] = ConstantClipBytes(targetId, 20f),
            ["anims/south.anim"] = ConstantClipBytes(targetId, 30f),
            ["anims/west.anim"] = ConstantClipBytes(targetId, 40f),
            ["anims/far.anim"] = ConstantClipBytes(targetId, 50f),
            ["anims/blend2d.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem, new PluginDefinition("game.level", register: [levelComp]));
        await app.StartAsync();

        var graphHandle = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/blend2d.animgraph");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", graphHandle)));
        var part = app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", targetId)),
            levelComp.Init(("value", 0f)));

        void SetXY(float x, float y)
        {
            var c = app.World.Get(root, AnimationComponents.AnimationController)!;
            c["param0"] = x;
            c["param1"] = y;
            app.World.Insert(root, AnimationComponents.AnimationController, c);
        }

        // Origin (0,0): top-4 are the 4 cardinal clips with equal 0.25 weights => 25.0.
        app.Step(0.05);
        var player = AnimationSlots.Player(app.World, root);
        Assert.Equal(1f, player.Weight(0) + player.Weight(1) + player.Weight(2) + player.Weight(3), 4);
        Assert.Equal(25f, (float)app.World.Get(part, levelComp)!["value"]!, 2);

        // Exact child (1,0): single slot with weight 1.0 => 20.0.
        SetXY(1f, 0f);
        app.Step(0.05);
        player = AnimationSlots.Player(app.World, root);
        Assert.Equal(1f, player.Weight(0), 4);
        Assert.Equal(0f, player.Weight(1), 4);
        Assert.Equal(20f, (float)app.World.Get(part, levelComp)!["value"]!, 2);

        // NE quadrant (0.5, 0.5): distSq = [0.5, 0.5, 2.5, 2.5, 4.5] => top-4 inv-distSq normalized => 88/4.8 = 18.3333.
        SetXY(0.5f, 0.5f);
        app.Step(0.05);
        player = AnimationSlots.Player(app.World, root);
        Assert.Equal(1f, player.Weight(0) + player.Weight(1) + player.Weight(2) + player.Weight(3), 4);
        Assert.Equal(88f / 4.8f, (float)app.World.Get(part, levelComp)!["value"]!, 2);
    }

    [Fact]
    public async Task AnimationControllerIsDeterministicAcrossRunsAndSurvivesSceneRoundtrip()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "speed"
            type = "float"
            default = 0.0

            [[parameters]]
            name = "hop"
            type = "bool"
            default = false

            [[states]]
            name = "idle"
            clip = "anims/idle.anim"

            [[states]]
            name = "hop"
            clip = "anims/hop.anim"

            [[transitions]]
            from = "idle"
            to = "hop"
            duration = 0.4
            conditions = [{ param = "hop", op = "eq", value = true }]
            """;

        byte[] MakeTransformClip(float x0, float x1) =>
            Encoding.UTF8.GetBytes(AnimationCodec.ToToml(new AnimationClipData(
                [new AnimationChannelData(targetId, "translation", [0f, 1f], [x0, 0f, 0f, x1, 0f, 0f], AnimationInterpolation.Linear)],
                Duration: 1f)));

        MemoryAssetSource MakeSource() => new("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/idle.anim"] = MakeTransformClip(0f, 2f),
            ["anims/hop.anim"] = MakeTransformClip(10f, 14f),
            ["anims/hero.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        async Task<(List<string> Hashes, string MidSceneToml)> RunSequence()
        {
            await using var app = CreateApp(AppMode.Play, MakeSource());
            await app.StartAsync();
            var gh = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/hero.animgraph");
            await app.Assets.SettledAsync();

            var root = app.World.Spawn(
                CoreComponents.SceneId.Init("hero"),
                CoreComponents.Transform.Init(),
                AnimationComponents.AnimationController.Init(("graph", gh)));
            app.World.Spawn(
                CoreComponents.SceneId.Init("part"),
                CoreComponents.Transform.Init(),
                CoreComponents.ChildOf.Init(("parent", root)),
                AnimationComponents.AnimationTarget.Init(("id", targetId)));

            var client = new ProtocolClient(app.Inspection!.CreateHandler());
            var hashes = new List<string>();
            app.Step(0.1);
            hashes.Add(WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash);

            await client.CallAsync("animation.controller_set_param", new JsonObject
            {
                ["entity"] = "hero",
                ["name"] = "hop",
                ["value"] = true,
            });
            app.Step(0.2); // Mid-crossfade (50%)
            hashes.Add(WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash);
            var midSceneToml = SceneCodec.SceneText(SceneCodec.SaveScene(app.World).Scene, app.Registry);

            app.Step(0.2); // Complete crossfade
            hashes.Add(WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash);
            app.Step(0.1);
            hashes.Add(WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash);
            return (hashes, midSceneToml);
        }

        var (hashesA, midSceneToml) = await RunSequence();
        var (hashesB, _) = await RunSequence();
        Assert.Equal(hashesA, hashesB);

        // Resume from mid-crossfade saved Scene TOML and verify identical final WorldHash.
        await using var resumed = CreateApp(AppMode.Play, MakeSource());
        await resumed.StartAsync();
        SceneCodec.LoadScene(resumed.World, SceneCodec.ParseScene(midSceneToml), SceneLoadMode.Replace);
        await resumed.Assets.SettledAsync();
        resumed.Assets.ApplyPending();
        Assert.Equal(hashesA[1], WorldHasher.Compute(resumed.World, resumed.Assets.ResolveCanonicalForHash).Hash);
        resumed.Step(0.2);
        Assert.Equal(hashesA[2], WorldHasher.Compute(resumed.World, resumed.Assets.ResolveCanonicalForHash).Hash);
        resumed.Step(0.1);
        Assert.Equal(hashesA[3], WorldHasher.Compute(resumed.World, resumed.Assets.ResolveCanonicalForHash).Hash);
    }

    [Fact]
    public async Task AnimationControllerInspectionMethodsSetParametersAndReportState()
    {
        var levelComp = CreateLevelComponent();
        var targetId = AnimationCodec.TargetId("Part");
        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "speed"
            type = "float"
            default = 0.25

            [[parameters]]
            name = "armed"
            type = "bool"
            default = false

            [[parameters]]
            name = "attack"
            type = "trigger"

            [[states]]
            name = "idle"
            clip = "anims/idle.anim"

            [[states]]
            name = "swing"
            clip = "anims/swing.anim"
            mode = "once"

            [[transitions]]
            from = "idle"
            to = "swing"
            duration = 0.5
            conditions = [
              { param = "armed", op = "eq", value = true },
              { param = "attack", op = "set" },
            ]
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/idle.anim"] = ConstantClipBytes(targetId, 1f),
            ["anims/swing.anim"] = ConstantClipBytes(targetId, 9f),
            ["anims/hero.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem, new PluginDefinition("game.level", register: [levelComp]));
        await app.StartAsync();
        var gh = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/hero.animgraph");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("hero"),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", gh)));
        var plain = app.World.Spawn(CoreComponents.SceneId.Init("plain"), CoreComponents.Transform.Init());
        app.Step(0.05);

        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var st0 = (JsonObject)(await client.CallAsync("animation.controller_state", new JsonObject { ["entity"] = "hero" }))!;
        Assert.True(st0["ready"]!.GetValue<bool>());
        Assert.Equal("idle", st0["state"]!.GetValue<string>());
        Assert.False(st0["transitioning"]!.GetValue<bool>());
        Assert.Equal(0.25, st0["parameters"]!["speed"]!.GetValue<double>(), 4);
        Assert.False(st0["parameters"]!["armed"]!.GetValue<bool>());

        await client.CallAsync("animation.controller_set_param", new JsonObject
        {
            ["entity"] = "hero",
            ["name"] = "speed",
            ["value"] = 2.5,
        });
        await client.CallAsync("animation.controller_set_param", new JsonObject
        {
            ["entity"] = "hero",
            ["name"] = "armed",
            ["value"] = true,
        });
        // Omitting value on trigger parameter fires it.
        await client.CallAsync("animation.controller_set_param", new JsonObject
        {
            ["entity"] = "hero",
            ["name"] = "attack",
        });

        app.Step(0.25); // 50% of 0.5s crossfade
        var stMid = (JsonObject)(await client.CallAsync("animation.controller_state", new JsonObject { ["entity"] = "hero" }))!;
        Assert.Equal("idle", stMid["state"]!.GetValue<string>());
        Assert.Equal("swing", stMid["nextState"]!.GetValue<string>());
        Assert.True(stMid["transitioning"]!.GetValue<bool>());
        Assert.Equal(0.5, stMid["transitionProgress"]!.GetValue<double>(), 3);
        Assert.Equal(2.5, stMid["parameters"]!["speed"]!.GetValue<double>(), 4);
        Assert.True(stMid["parameters"]!["armed"]!.GetValue<bool>());
        Assert.False(stMid["parameters"]!["attack"]!.GetValue<bool>()); // consumed

        app.Step(0.25); // Finish crossfade
        var stDone = (JsonObject)(await client.CallAsync("animation.controller_state", new JsonObject { ["entity"] = "hero" }))!;
        Assert.Equal("swing", stDone["state"]!.GetValue<string>());
        Assert.Null(stDone["nextState"]);
        Assert.False(stDone["transitioning"]!.GetValue<bool>());

        // Error cases
        await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("animation.controller_set_param", new JsonObject
        {
            ["entity"] = "hero",
            ["name"] = "nonexistent",
            ["value"] = 1.0,
        }));
        // Bool and trigger parameters take only true, false, 0 or 1.
        foreach (var (name, value) in new[] { ("armed", 0.5), ("attack", 2.0) })
        {
            var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("animation.controller_set_param", new JsonObject
            {
                ["entity"] = "hero",
                ["name"] = name,
                ["value"] = value,
            }));
            Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);
            Assert.Contains($"\"{name}\"", err.Message, StringComparison.Ordinal);
        }
        Assert.True(((JsonObject)(await client.CallAsync("animation.controller_state", new JsonObject { ["entity"] = "hero" }))!)["parameters"]!["armed"]!.GetValue<bool>());
        await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("animation.controller_state", new JsonObject
        {
            ["entity"] = "plain",
        }));
    }

    [Fact]
    public async Task AnimGraphRejectsSinglePrecisionOverflowInCodecAndSetParam()
    {
        var overflowSpeedToml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[states]]
            name = "idle"
            clip = "anims/idle.anim"
            speed = 1e40
            """;
        Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml(overflowSpeedToml, "overflow-speed.animgraph"));

        var overflowThresholdToml = """
            format = "icicle.animationGraph@1"
            defaultState = "locomotion"

            [[parameters]]
            name = "speed"
            type = "float"

            [[states]]
            name = "locomotion"
            blendType = "1d"
            param = "speed"

            [[states.children]]
            clip = "anims/run.anim"
            threshold = -1e40
            """;
        Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml(overflowThresholdToml, "overflow-threshold.animgraph"));

        var validGraphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "speed"
            type = "float"
            default = 0.5

            [[states]]
            name = "idle"
            clip = "anims/idle.anim"
            """;
        var targetId = AnimationCodec.TargetId("Part");
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/idle.anim"] = ConstantClipBytes(targetId, 1f),
            ["anims/hero.animgraph"] = Encoding.UTF8.GetBytes(validGraphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var gh = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/hero.animgraph");
        await app.Assets.SettledAsync();

        app.World.Spawn(
            CoreComponents.SceneId.Init("hero"),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", gh)));
        app.Step(0.05);

        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("animation.controller_set_param", new JsonObject
        {
            ["entity"] = "hero",
            ["name"] = "speed",
            ["value"] = 1e40,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);

        var st = (JsonObject)(await client.CallAsync("animation.controller_state", new JsonObject { ["entity"] = "hero" }))!;
        Assert.Equal(0.5, st["parameters"]!["speed"]!.GetValue<double>(), 4);
        Assert.False(st.ContainsKey("layers"));
        Assert.Null(app.World.Get(app.World.FindBySceneId("hero")!.Value, AnimationComponents.AnimationLayers));
    }

    [Fact]
    public void MultiLayerAnimGraphTomlRoundtripsAndRejectsInvalidLayers()
    {
        var toml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "aimWeight"
            type = "float"
            default = 0.75

            [[parameters]]
            name = "aiming"
            type = "bool"

            [[states]]
            name = "idle"
            clip = "anims/idle.anim"

            [[layers]]
            name = "upper"
            blendMode = "override"
            weight = 0.8
            weightParam = "aimWeight"
            defaultState = "aimIdle"

            [layers.mask]
            include = ["UpperBody/*", "Spine"]
            exclude = ["UpperBody/LeftHand"]

            [[layers.states]]
            name = "aimIdle"
            clip = "anims/aim_idle.anim"

            [[layers.states]]
            name = "aimFire"
            clip = "anims/aim_fire.anim"
            mode = "once"

            [[layers.transitions]]
            from = "aimIdle"
            to = "aimFire"
            duration = 0.1
            conditions = [{ param = "aiming", op = "eq", value = true }]

            [[layers]]
            name = "recoil"
            blendMode = "additive"
            weight = 0.5
            defaultState = "kick"

            [[layers.states]]
            name = "kick"
            clip = "anims/kick.anim"
            """;

        var parsed = AnimationGraphCodec.FromToml(toml, "layered.animgraph");
        Assert.Equal(2, parsed.Layers.Count);
        Assert.Equal("upper", parsed.Layers[0].Name);
        Assert.Equal(AnimationLayerBlendMode.Override, parsed.Layers[0].BlendMode);
        Assert.Equal(0.8f, parsed.Layers[0].Weight, 4);
        Assert.Equal("aimWeight", parsed.Layers[0].WeightParam);
        Assert.Equal(["UpperBody/*", "Spine"], parsed.Layers[0].Mask!.Include);
        Assert.Equal(["UpperBody/LeftHand"], parsed.Layers[0].Mask!.Exclude);
        Assert.Equal("recoil", parsed.Layers[1].Name);
        Assert.Equal(AnimationLayerBlendMode.Additive, parsed.Layers[1].BlendMode);

        var emitted = AnimationGraphCodec.ToToml(parsed);
        var reparsed = AnimationGraphCodec.FromToml(emitted, "roundtrip.animgraph");
        Assert.Equal(emitted, AnimationGraphCodec.ToToml(reparsed));

        // Resolve collects all overlay clips into Dependencies.
        var resolved = AnimationGraphCodec.Resolve(parsed, _ => 1u);
        Assert.Contains("icicle.animationClip:anims/aim_idle.anim", resolved.Dependencies);
        Assert.Contains("icicle.animationClip:anims/aim_fire.anim", resolved.Dependencies);
        Assert.Contains("icicle.animationClip:anims/kick.anim", resolved.Dependencies);

        // Single-layer graph omits "layers" in JSON/TOML.
        var single = AnimationGraphCodec.FromToml("format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"");
        Assert.False(AnimationGraphCodec.ToJson(single).ContainsKey("layers"));
        Assert.DoesNotContain("layers", AnimationGraphCodec.ToToml(single), StringComparison.Ordinal);

        // Mask glob & exact-hash fallback behavior.
        var mask = resolved.OverlayLayers[0].Mask!;
        Assert.True(mask.Matches(AnimationCodec.TargetId("UpperBody/RightArm"), "UpperBody/RightArm"));
        Assert.False(mask.Matches(AnimationCodec.TargetId("UpperBody/LeftHand"), "UpperBody/LeftHand")); // excluded
        Assert.False(mask.Matches(AnimationCodec.TargetId("LowerBody/Leg"), "LowerBody/Leg"));
        Assert.True(mask.Matches(AnimationCodec.TargetId("Spine"), null)); // exact-hash fallback without targetPath!
        Assert.False(mask.Matches(AnimationCodec.TargetId("UpperBody/RightArm"), null)); // glob needs path

        // Fail-closed validation: >3 layers, duplicate name, "base" name, non-float weightParam, out-of-range weight, bad blendMode.
        var tooMany = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"
            [[states]]
            name = "idle"
            clip = "a.anim"
            [[layers]]
            name = "l1"
            defaultState = "s"
            [[layers.states]]
            name = "s"
            clip = "a.anim"
            [[layers]]
            name = "l2"
            defaultState = "s"
            [[layers.states]]
            name = "s"
            clip = "a.anim"
            [[layers]]
            name = "l3"
            defaultState = "s"
            [[layers.states]]
            name = "s"
            clip = "a.anim"
            [[layers]]
            name = "l4"
            defaultState = "s"
            [[layers.states]]
            name = "s"
            clip = "a.anim"
            """;
        Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml(tooMany));
        Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml(
            "format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[layers]]\nname = \"base\"\ndefaultState = \"s\"\n[[layers.states]]\nname = \"s\"\nclip = \"a.anim\""));
        Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml(
            "format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[parameters]]\nname = \"flag\"\ntype = \"bool\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[layers]]\nname = \"u\"\nweightParam = \"flag\"\ndefaultState = \"s\"\n[[layers.states]]\nname = \"s\"\nclip = \"a.anim\""));
        Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml(
            "format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[layers]]\nname = \"u\"\nweight = 1.5\ndefaultState = \"s\"\n[[layers.states]]\nname = \"s\"\nclip = \"a.anim\""));
        Assert.Throws<FormatException>(() => AnimationGraphCodec.FromToml(
            "format = \"icicle.animationGraph@1\"\ndefaultState = \"idle\"\n[[states]]\nname = \"idle\"\nclip = \"a.anim\"\n[[layers]]\nname = \"u\"\nblendMode = \"multiply\"\ndefaultState = \"s\"\n[[layers.states]]\nname = \"s\"\nclip = \"a.anim\""));
    }

    [Fact]
    public async Task LayeredOverrideAdditiveMasksAndControllerStateWorkDeterministically()
    {
        var armId = AnimationCodec.TargetId("UpperBody/Arm");
        var legId = AnimationCodec.TargetId("LowerBody/Leg");
        var spineId = AnimationCodec.TargetId("Spine");
        var paths = new Dictionary<uint, string>
        {
            [armId] = "UpperBody/Arm",
            [legId] = "LowerBody/Leg",
            [spineId] = "Spine",
        };

        var tagComp = ComponentDefinition.Define(
            "game.AnimTag",
            ComponentSchema.Create(
                ("level", FieldSchema.F32.Default(100f).Animatable()),
                ("stage", FieldSchema.I32.Default(1).Animatable())));

        // Base clip: arm x=0, rot=identity, morph[0]=0.2; leg x=10, stage=2; spine not animated by base!
        var baseClip = new AnimationClipData(
            [
                new AnimationChannelData(armId, "translation", [0f, 1f], [0f, 0f, 0f, 0f, 0f, 0f]),
                new AnimationChannelData(armId, "rotation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f]),
                new AnimationChannelData(armId, "icicle.MorphWeights.weights[0]", [0f, 1f], [0.2f, 0.2f]),
                new AnimationChannelData(armId, "game.AnimTag.stage", [0f, 1f], [2f, 2f], AnimationInterpolation.Step),
                new AnimationChannelData(legId, "translation", [0f, 1f], [10f, 0f, 0f, 10f, 0f, 0f]),
            ],
            Duration: 1f,
            TargetPaths: paths);

        // Override clip: arm x=4, rot=90deg Z, morph[0]=0.8, stage=5; leg x=99 (masked out!); spine level=200 (seeded from 100!)
        var q90 = new float[] { 0f, 0f, MathF.Sin(MathF.PI * 0.25f), MathF.Cos(MathF.PI * 0.25f) };
        var overrideClip = new AnimationClipData(
            [
                new AnimationChannelData(armId, "translation", [0f, 1f], [4f, 0f, 0f, 4f, 0f, 0f]),
                new AnimationChannelData(armId, "rotation", [0f, 1f], [.. q90, .. q90]),
                new AnimationChannelData(armId, "icicle.MorphWeights.weights[0]", [0f, 1f], [0.8f, 0.8f]),
                new AnimationChannelData(armId, "game.AnimTag.stage", [0f, 1f], [5f, 5f], AnimationInterpolation.Step),
                new AnimationChannelData(legId, "translation", [0f, 1f], [99f, 0f, 0f, 99f, 0f, 0f]),
                new AnimationChannelData(spineId, "game.AnimTag.level", [0f, 1f], [200f, 200f]),
            ],
            Duration: 1f,
            TargetPaths: paths);

        // Additive clip: at t=0 (reference) arm x=1, rot=identity; at t=1 arm x=5 (+4 delta), rot=+90deg Z, stage=9 (skipped for additive!)
        var additiveClip = new AnimationClipData(
            [
                new AnimationChannelData(armId, "translation", [0f, 1f], [1f, 0f, 0f, 5f, 0f, 0f]),
                new AnimationChannelData(armId, "rotation", [0f, 1f], [0f, 0f, 0f, 1f, .. q90]),
                new AnimationChannelData(armId, "game.AnimTag.stage", [0f, 1f], [9f, 9f], AnimationInterpolation.Step),
            ],
            Duration: 1f,
            TargetPaths: paths);

        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "base"

            [[parameters]]
            name = "upperW"
            type = "float"
            default = 0.5

            [[parameters]]
            name = "addW"
            type = "float"
            default = 0.5

            [[states]]
            name = "base"
            clip = "anims/base.anim"

            [[layers]]
            name = "upper"
            blendMode = "override"
            weightParam = "upperW"
            defaultState = "aim"

            [layers.mask]
            include = ["UpperBody/*", "Spine"]

            [[layers.states]]
            name = "aim"
            clip = "anims/override.anim"

            [[layers]]
            name = "recoil"
            blendMode = "additive"
            weightParam = "addW"
            defaultState = "kick"

            [layers.mask]
            include = ["UpperBody/*"]

            [[layers.states]]
            name = "kick"
            clip = "anims/additive.anim"
            mode = "once"
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/base.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(baseClip)),
            ["anims/override.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(overrideClip)),
            ["anims/additive.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(additiveClip)),
            ["anims/layered.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem, new PluginDefinition("game.animtag", register: [tagComp]));
        await app.StartAsync();
        var gh = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/layered.animgraph");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("hero"),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", gh)));
        var arm = app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", armId)),
            AnimationComponents.MorphWeights.Init(),
            tagComp.Init());
        var leg = app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", legId)));
        var spine = app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", spineId)),
            tagComp.Init(("level", 100f)));

        // Step 1.0s: EnsureLayers attaches AnimationLayers in First, then Controller+Advance+Apply run in PostUpdate!
        // Base arm: x=0, rot=0deg, morph[0]=0.2, stage=2
        // Override (w=0.5): arm x=0+(4-0)*0.5 = 2.0, rot=45deg Z, morph[0]=0.2+(0.8-0.2)*0.5 = 0.5, stage=5 (w>=0.5)
        // Additive (at t=1.0, delta x=+4, delta rot=+90deg Z, w=0.5):
        //   arm x = 2.0 + 4.0*0.5 = 4.0!
        //   arm rot = 45deg + 45deg = 90deg Z!
        //   arm stage stays 5 (additive skips int)!
        // Leg (masked out of both layers): x=10.0 untouched!
        // Spine (not in base, seeded from 100 -> override 200 @ w=0.5): 150.0!
        app.Step(1.0);

        Assert.NotNull(app.World.Get(root, AnimationComponents.AnimationLayers));
        var armPos = (float[])app.World.Get(arm, CoreComponents.Transform)!["translation"]!;
        var armRot = (float[])app.World.Get(arm, CoreComponents.Transform)!["rotation"]!;
        var armMorph = AnimationCodec.ToFloatArray(app.World.Get(arm, AnimationComponents.MorphWeights)!["weights"]!);
        var armStage = (int)app.World.Get(arm, tagComp)!["stage"]!;
        var legPos = (float[])app.World.Get(leg, CoreComponents.Transform)!["translation"]!;
        var spineLevel = (float)app.World.Get(spine, tagComp)!["level"]!;

        Assert.Equal(4.0f, armPos[0], 3);
        Assert.Equal(MathF.PI * 0.5f, TransformMath.Angle2D(new(armRot[0], armRot[1], armRot[2], armRot[3])), 3);
        Assert.Equal(0.5f, armMorph[0], 3);
        Assert.Equal(5, armStage);
        Assert.Equal(10.0f, legPos[0], 3);
        Assert.Equal(150.0f, spineLevel, 2);

        // Inspection RPC animation.controller_state reports "layers".
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var st = (JsonObject)(await client.CallAsync("animation.controller_state", new JsonObject { ["entity"] = "hero" }))!;
        var layersArr = st["layers"]!.AsArray();
        Assert.Equal(2, layersArr.Count);
        Assert.Equal("upper", layersArr[0]!["name"]!.GetValue<string>());
        Assert.Equal("override", layersArr[0]!["blendMode"]!.GetValue<string>());
        Assert.Equal("aim", layersArr[0]!["state"]!.GetValue<string>());
        Assert.Equal(0.5, layersArr[0]!["weight"]!.GetValue<double>(), 3);
        Assert.Equal("recoil", layersArr[1]!["name"]!.GetValue<string>());
        Assert.Equal("additive", layersArr[1]!["blendMode"]!.GetValue<string>());
        Assert.Equal("kick", layersArr[1]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task LayeredAnimGraphIsDeterministicAndSurvivesSceneRoundtrip()
    {
        var armId = AnimationCodec.TargetId("UpperBody/Arm");
        var paths = new Dictionary<uint, string> { [armId] = "UpperBody/Arm" };
        var baseClip = new AnimationClipData(
            [new AnimationChannelData(armId, "translation", [0f, 1f], [0f, 0f, 0f, 2f, 0f, 0f])],
            Duration: 1f,
            TargetPaths: paths);
        var aimClip = new AnimationClipData(
            [new AnimationChannelData(armId, "translation", [0f, 1f], [10f, 0f, 0f, 14f, 0f, 0f])],
            Duration: 1f,
            TargetPaths: paths);
        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "base"

            [[parameters]]
            name = "aimW"
            type = "float"
            default = 0.5

            [[states]]
            name = "base"
            clip = "anims/base.anim"

            [[layers]]
            name = "upper"
            blendMode = "override"
            weightParam = "aimW"
            defaultState = "aim"

            [layers.mask]
            include = ["UpperBody/*"]

            [[layers.states]]
            name = "aim"
            clip = "anims/aim.anim"
            """;

        MemoryAssetSource MakeSource() => new("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/base.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(baseClip)),
            ["anims/aim.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(aimClip)),
            ["anims/layered.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        async Task<(string Hash1, string Hash2, string MidToml)> RunOnce()
        {
            await using var app = CreateApp(AppMode.Play, MakeSource());
            await app.StartAsync();
            var gh = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/layered.animgraph");
            await app.Assets.SettledAsync();

            var root = app.World.Spawn(
                CoreComponents.SceneId.Init("hero"),
                CoreComponents.Transform.Init(),
                AnimationComponents.AnimationController.Init(("graph", gh)));
            app.World.Spawn(
                CoreComponents.SceneId.Init("arm"),
                CoreComponents.Transform.Init(),
                CoreComponents.ChildOf.Init(("parent", root)),
                AnimationComponents.AnimationTarget.Init(("id", armId)));

            app.Step(0.25);
            var h1 = WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash;
            var midToml = SceneCodec.SceneText(SceneCodec.SaveScene(app.World).Scene, app.Registry);
            app.Step(0.25);
            var h2 = WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash;
            return (h1, h2, midToml);
        }

        var (h1A, h2A, midToml) = await RunOnce();
        var (h1B, h2B, _) = await RunOnce();
        Assert.Equal(h1A, h1B);
        Assert.Equal(h2A, h2B);

        await using var resumed = CreateApp(AppMode.Play, MakeSource());
        await resumed.StartAsync();
        SceneCodec.LoadScene(resumed.World, SceneCodec.ParseScene(midToml), SceneLoadMode.Replace);
        await resumed.Assets.SettledAsync();
        resumed.Assets.ApplyPending();
        Assert.Equal(h1A, WorldHasher.Compute(resumed.World, resumed.Assets.ResolveCanonicalForHash).Hash);
        resumed.Step(0.25);
        Assert.Equal(h2A, WorldHasher.Compute(resumed.World, resumed.Assets.ResolveCanonicalForHash).Hash);
    }

    [Fact]
    public async Task OverlayNonBaseChannelsHoldConstantDisplacementAndRestoreRestPoseWithoutDrift()
    {
        var baseBoneId = AnimationCodec.TargetId("LowerBody/Leg");
        var addBoneId = AnimationCodec.TargetId("UpperBody/Head");
        var ovrBoneId = AnimationCodec.TargetId("UpperBody/Arm");
        var mixBoneId = AnimationCodec.TargetId("UpperBody/Torso");
        var paths = new Dictionary<uint, string>
        {
            [baseBoneId] = "LowerBody/Leg",
            [addBoneId] = "UpperBody/Head",
            [ovrBoneId] = "UpperBody/Arm",
            [mixBoneId] = "UpperBody/Torso",
        };

        // Base only animates Leg.translation and Torso.translation[0] (scalar X); Head and Arm are NOT in Base!
        var baseClip = new AnimationClipData(
            [
                new AnimationChannelData(baseBoneId, "translation", [0f, 1f], [1f, 0f, 0f, 1f, 0f, 0f]),
                new AnimationChannelData(mixBoneId, "icicle.Transform.translation[0]", [0f, 1f], [10f, 10f]),
            ],
            Duration: 1f,
            TargetPaths: paths);

        // Additive overlay on Head (not in Base): ref t=0 is (0,0,0), t=0..1 jumps immediately after 0 to (+4, 0, 0) via step/linear.
        var addClip = new AnimationClipData(
            [
                new AnimationChannelData(addBoneId, "translation", [0f, 0.01f, 1f], [0f, 0f, 0f, 4f, 0f, 0f, 4f, 0f, 0f]),
            ],
            Duration: 1f,
            TargetPaths: paths);

        // Partial-weight override on Arm (not in Base) and Torso full translation[0..3] (overlaps Base's scalar X!).
        var ovrClip = new AnimationClipData(
            [
                new AnimationChannelData(ovrBoneId, "translation", [0f, 1f], [12f, 6f, 0f, 12f, 6f, 0f]),
                new AnimationChannelData(mixBoneId, "translation", [0f, 1f], [20f, 20f, 20f, 20f, 20f, 20f]),
            ],
            Duration: 1f,
            TargetPaths: paths);

        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "addW"
            type = "float"
            default = 0.5

            [[parameters]]
            name = "ovrW"
            type = "float"
            default = 0.5

            [[states]]
            name = "idle"
            clip = "anims/base.anim"

            [[layers]]
            name = "addLayer"
            blendMode = "additive"
            weightParam = "addW"
            defaultState = "on"

            [[layers.states]]
            name = "on"
            clip = "anims/add.anim"
            mode = "once"

            [[layers]]
            name = "ovrLayer"
            blendMode = "override"
            weightParam = "ovrW"
            defaultState = "on"

            [[layers.states]]
            name = "on"
            clip = "anims/ovr.anim"
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/base.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(baseClip)),
            ["anims/add.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(addClip)),
            ["anims/ovr.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(ovrClip)),
            ["anims/graph.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var gh = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/graph.animgraph");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("hero"),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", gh)));
        app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", baseBoneId)));
        var head = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 2f, 3f, 4f })),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", addBoneId)));
        var arm = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 2f, 2f, 5f })),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", ovrBoneId)));
        var torso = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 1f, 2f, 4f })),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", mixBoneId)));

        // Step 60 frames: neither additive nor partial-weight override may drift or accumulate!
        for (var i = 0; i < 60; i++)
            app.Step(1.0 / 60.0);

        // Head rest pose is (2, 3, 4); additive delta is (+4, 0, 0) * 0.5 = (+2, 0, 0) -> (4, 3, 4).
        var headPos = (float[])app.World.Get(head, CoreComponents.Transform)!["translation"]!;
        Assert.Equal(4f, headPos[0], 3);
        Assert.Equal(3f, headPos[1], 3);
        Assert.Equal(4f, headPos[2], 3);

        // Arm rest pose is (2, 2, 5); override target (12, 6, 0) @ 0.5 -> (7, 4, 2.5) (must NOT converge toward 12, 6, 0!).
        var armPos = (float[])app.World.Get(arm, CoreComponents.Transform)!["translation"]!;
        Assert.Equal(7f, armPos[0], 3);
        Assert.Equal(4f, armPos[1], 3);
        Assert.Equal(2.5f, armPos[2], 3);

        // Torso: Base drives X=10, Rest Pose gives Y=2, Z=4; override target (20, 20, 20) @ 0.5 -> (15, 11, 12).
        var torsoPos = (float[])app.World.Get(torso, CoreComponents.Transform)!["translation"]!;
        Assert.Equal(15f, torsoPos[0], 3);
        Assert.Equal(11f, torsoPos[1], 3);
        Assert.Equal(12f, torsoPos[2], 3);

        // Dropping overlay weights back to 0 must cleanly restore exact Rest Pose on non-base channels!
        var ctrl = app.World.Get(root, AnimationComponents.AnimationController)!;
        ctrl["param0"] = 0f;
        ctrl["param1"] = 0f;
        app.World.Insert(root, AnimationComponents.AnimationController, ctrl);
        app.Step(1.0 / 60.0);

        headPos = (float[])app.World.Get(head, CoreComponents.Transform)!["translation"]!;
        Assert.Equal(2f, headPos[0], 3);
        Assert.Equal(3f, headPos[1], 3);
        Assert.Equal(4f, headPos[2], 3);

        armPos = (float[])app.World.Get(arm, CoreComponents.Transform)!["translation"]!;
        Assert.Equal(2f, armPos[0], 3);
        Assert.Equal(2f, armPos[1], 3);
        Assert.Equal(5f, armPos[2], 3);

        // Torso X stays driven by Base (10), while Y and Z restore to exact Rest Pose (2, 4).
        torsoPos = (float[])app.World.Get(torso, CoreComponents.Transform)!["translation"]!;
        Assert.Equal(10f, torsoPos[0], 3);
        Assert.Equal(2f, torsoPos[1], 3);
        Assert.Equal(4f, torsoPos[2], 3);
    }

    [Fact]
    public async Task SwitchingFromMultiLayerGraphToSingleLayerGraphClearsStaleOverlaySlotsAndRestoresPose()
    {
        var armId = AnimationCodec.TargetId("UpperBody/Arm");
        var headId = AnimationCodec.TargetId("UpperBody/Head");
        var paths = new Dictionary<uint, string>
        {
            [armId] = "UpperBody/Arm",
            [headId] = "UpperBody/Head",
        };

        var baseClip = new AnimationClipData(
            [new AnimationChannelData(armId, "translation", [0f, 1f], [0f, 0f, 0f, 0f, 0f, 0f])],
            Duration: 1f,
            TargetPaths: paths);
        var overlayClip = new AnimationClipData(
            [
                new AnimationChannelData(armId, "translation", [0f, 1f], [10f, 0f, 0f, 10f, 0f, 0f]),
                new AnimationChannelData(headId, "translation", [0f, 1f], [8f, 0f, 0f, 8f, 0f, 0f]),
            ],
            Duration: 1f,
            Events: [new AnimationEventData(0.25f, "overlay.tick")],
            TargetPaths: paths);

        var multiToml = """
            format = "icicle.animationGraph@1"
            defaultState = "base"

            [[states]]
            name = "base"
            clip = "anims/base.anim"

            [[layers]]
            name = "upper"
            blendMode = "override"
            weight = 1.0
            defaultState = "aim"

            [[layers.states]]
            name = "aim"
            clip = "anims/overlay.anim"
            """;

        var singleToml = """
            format = "icicle.animationGraph@1"
            defaultState = "base"

            [[states]]
            name = "base"
            clip = "anims/base.anim"
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/base.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(baseClip)),
            ["anims/overlay.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(overlayClip)),
            ["anims/multi.animgraph"] = Encoding.UTF8.GetBytes(multiToml),
            ["anims/single.animgraph"] = Encoding.UTF8.GetBytes(singleToml),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var multiH = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/multi.animgraph");
        var singleH = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/single.animgraph");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", multiH)));
        var arm = app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", armId)));
        var head = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 1f, 2f, 3f })),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", headId)));

        app.Step(0.1);
        Assert.Equal(10f, ((float[])app.World.Get(arm, CoreComponents.Transform)!["translation"]!)[0], 3);
        Assert.Equal(8f, ((float[])app.World.Get(head, CoreComponents.Transform)!["translation"]!)[0], 3);

        // Switch controller to single-layer graph: all overlay slots must be cleared and stop animating/emitting!
        var ctrl = app.World.Get(root, AnimationComponents.AnimationController)!;
        ctrl["graph"] = singleH;
        app.World.Insert(root, AnimationComponents.AnimationController, ctrl);

        var (_, evCursor) = app.World.Messages.Live(AnimationComponents.AnimationEvent);
        app.Step(0.5);

        Assert.Equal(0f, ((float[])app.World.Get(arm, CoreComponents.Transform)!["translation"]!)[0], 3);
        Assert.Equal(1f, ((float[])app.World.Get(head, CoreComponents.Transform)!["translation"]!)[0], 3);

        var layers = AnimationSlots.Layers(app.World, root);
        for (var l = 0; l < AnimationComponents.MaxOverlayLayers; l++)
        {
            Assert.Equal(0f, layers.Weight(l), 4);
            for (var s = 0; s < AnimationSlots.Count; s++) Assert.Equal(0u, layers.Slots(l).Clip(s));
        }

        var (first, end) = app.World.Messages.Live(AnimationComponents.AnimationEvent);
        var fired = app.World.Messages.Read(AnimationComponents.AnimationEvent, Math.Max(first, evCursor), end).ToList();
        Assert.Empty(fired);
    }

    [Fact]
    public async Task BlendTreesWithDuplicateClipHandleCoalesceIntoSingleSlotWithoutDoubleFiringEvents()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events: [new AnimationEventData(0.25f, "step")]);

        var graph1DToml = """
            format = "icicle.animationGraph@1"
            defaultState = "loco"

            [[parameters]]
            name = "speed"
            type = "float"
            default = 0.5

            [[states]]
            name = "loco"
            blendType = "1d"
            param = "speed"

            [[states.children]]
            clip = "anims/run.anim"
            threshold = 0.0
            speed = 1.0

            [[states.children]]
            clip = "anims/run.anim"
            threshold = 1.0
            speed = 1.0
            """;

        var graph2DToml = """
            format = "icicle.animationGraph@1"
            defaultState = "loco2d"

            [[parameters]]
            name = "vx"
            type = "float"
            default = 0.5

            [[parameters]]
            name = "vy"
            type = "float"
            default = 0.5

            [[states]]
            name = "loco2d"
            blendType = "2d"
            paramX = "vx"
            paramY = "vy"

            [[states.children]]
            clip = "anims/run.anim"
            x = 0.0
            y = 0.0

            [[states.children]]
            clip = "anims/run.anim"
            x = 1.0
            y = 1.0
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/run.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
            ["anims/b1d.animgraph"] = Encoding.UTF8.GetBytes(graph1DToml),
            ["anims/b2d.animgraph"] = Encoding.UTF8.GetBytes(graph2DToml),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var g1 = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/b1d.animgraph");
        var g2 = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/b2d.animgraph");
        await app.Assets.SettledAsync();

        var e1 = app.World.Spawn(CoreComponents.Transform.Init(), AnimationComponents.AnimationController.Init(("graph", g1)));
        var e2 = app.World.Spawn(CoreComponents.Transform.Init(), AnimationComponents.AnimationController.Init(("graph", g2)));

        app.Step(0.5);

        // Each player must hold only ONE active slot with merged weight 1.0!
        foreach (var ent in new[] { e1, e2 })
        {
            var player = AnimationSlots.Player(app.World, ent);
            Assert.NotEqual(0u, player.Clip(0));
            for (var s = 1; s < AnimationSlots.Count; s++) Assert.Equal(0u, player.Clip(s));
            Assert.Equal(1f, player.Weight(0), 3);
        }

        // Each entity must emit "step" ONCE, never twice!
        var (first, end) = app.World.Messages.Live(AnimationComponents.AnimationEvent);
        var msgs = app.World.Messages.Read(AnimationComponents.AnimationEvent, first, end).ToList();
        Assert.Equal(1, msgs.Count(m => (Entity)m["player"]! == e1 && (string)m["name"]! == "step"));
        Assert.Equal(1, msgs.Count(m => (Entity)m["player"]! == e2 && (string)m["name"]! == "step"));
    }

    [Fact]
    public async Task TransitionBetweenStatesSharingClipBlendsSpeedLinearly()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f);

        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "slow"

            [[parameters]]
            name = "fast"
            type = "bool"
            default = false

            [[states]]
            name = "slow"
            clip = "anims/move.anim"
            speed = 1.0
            mode = "loop"

            [[states]]
            name = "fast"
            clip = "anims/move.anim"
            speed = 2.0
            mode = "loop"

            [[transitions]]
            from = "slow"
            to = "fast"
            duration = 1.0
            conditions = [
              { param = "fast", op = "eq", value = true },
            ]
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/move.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
            ["anims/g.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var gh = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/g.animgraph");
        await app.Assets.SettledAsync();

        var ent = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", gh)));

        app.Step(0.01);
        Assert.Equal(1.0f, AnimationSlots.Player(app.World, ent).Speed(0), 3);

        // Trigger 1.0s transition slow(1.0) -> fast(2.0).
        var ctrl = app.World.Get(ent, AnimationComponents.AnimationController)!;
        ctrl["param0"] = 1f;
        app.World.Insert(ent, AnimationComponents.AnimationController, ctrl);

        app.Step(0.25);
        Assert.Equal(1.25f, AnimationSlots.Player(app.World, ent).Speed(0), 3);

        app.Step(0.25);
        Assert.Equal(1.50f, AnimationSlots.Player(app.World, ent).Speed(0), 3);

        app.Step(0.25);
        Assert.Equal(1.75f, AnimationSlots.Player(app.World, ent).Speed(0), 3);

        app.Step(0.30);
        Assert.Equal(2.00f, AnimationSlots.Player(app.World, ent).Speed(0), 3);
    }

    [Fact]
    public async Task NonFiniteControllerParameterFailsTheStep()
    {
        var targetId = AnimationCodec.TargetId("Arm");
        var graphToml = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "upperWeight"
            type = "float"
            default = 0.5

            [[parameters]]
            name = "reach"
            type = "float"

            [[states]]
            name = "idle"
            clip = "anims/base.anim"

            [[layers]]
            name = "upper"
            weightParam = "upperWeight"
            blendMode = "override"
            defaultState = "wave"

            [[layers.states]]
            name = "wave"
            blendType = "1d"
            param = "reach"

            [[layers.states.children]]
            clip = "anims/low.anim"
            threshold = 0.0

            [[layers.states.children]]
            clip = "anims/high.anim"
            threshold = 1.0
            """;

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/base.anim"] = ConstantClipBytes(targetId, 0f),
            ["anims/low.anim"] = ConstantClipBytes(targetId, 10f),
            ["anims/high.anim"] = ConstantClipBytes(targetId, 20f),
            ["anims/g.animgraph"] = Encoding.UTF8.GetBytes(graphToml),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var gh = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/g.animgraph");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init(("graph", gh), ("param1", 0.5f)));
        app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationTarget.Init(("id", targetId)));
        app.Step(0.1);

        var ctrl = app.World.Get(root, AnimationComponents.AnimationController)!;
        ctrl["param1"] = float.NaN;
        app.World.Insert(root, AnimationComponents.AnimationController, ctrl);

        var ex = Assert.Throws<InvalidOperationException>(() => app.Step(0.1));
        Assert.Contains("\"reach\"", ex.Message, StringComparison.Ordinal);
        Assert.Contains("NaN", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NanPlayerSlotWeightKeepsBoneTransformsFinite()
    {
        var targetId = AnimationCodec.TargetId("Arm");
        var baseClip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/base.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(baseClip)),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var baseHandle = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/base.anim");
        await app.Assets.SettledAsync();

        // A NaN slot weight next to a valid slot.
        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init(
                new AnimationPlayerData(baseHandle, baseHandle, 0u, 0u,
                    new(0.5f, 0.5f, 0f, 0f),
                    new(1f, 1f, 1f, 1f),
                    new(float.NaN, 1f, 0f, 0f),
                    default, 0u, 0u, 0u, 0u)));
        var arm = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationTarget.Init(("id", targetId)));

        app.Step(0.1);

        var tr = app.World.Get(arm, CoreComponents.Transform)!;
        foreach (var v in AnimationCodec.ToFloatArray(tr["translation"]!))
            Assert.True(float.IsFinite(v), $"Non-finite translation {v}");
        foreach (var v in AnimationCodec.ToFloatArray(tr["rotation"]!))
            Assert.True(float.IsFinite(v), $"Non-finite rotation {v}");
        foreach (var v in AnimationCodec.ToFloatArray(tr["scale"]!))
            Assert.True(float.IsFinite(v), $"Non-finite scale {v}");
    }

    [Fact]
    public void AnimationClipMaskedChannelCacheDoesNotPinCollectedMasks()
    {
        var armId = AnimationCodec.TargetId("Arm");
        var legId = AnimationCodec.TargetId("Leg");
        var clipData = new AnimationClipData(
        [
            new AnimationChannelData(armId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f]),
            new AnimationChannelData(legId, "translation", [0f, 1f], [0f, 0f, 0f, 2f, 0f, 0f]),
        ],
            Duration: 1f,
            TargetPaths: new Dictionary<uint, string> { [armId] = "Spine/Arm", [legId] = "Pelvis/Leg" });

        var assembled = App.Assemble([TransformPlugin.Instance, AnimationPlugin.Instance]);
        var clip = AnimationCodec.DecodeBinary(AnimationCodec.EncodeBinary(clipData), assembled.Registry, "mask.anim");

        var weak = PopulateTemporaryMask(clip, armId, legId);
        for (var i = 0; i < 4 && weak.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference PopulateTemporaryMask(AnimationClip clip, uint armId, uint legId)
    {
        var tempMask = new AnimationGraphMask(new AnimationGraphMaskData(["Spine/**"]));
        var resolved = clip.GetResolvedChannels(CoreComponents.Transform, tempMask);
        Assert.True(resolved.ContainsKey(armId));
        Assert.False(resolved.ContainsKey(legId));
        return new WeakReference(tempMask);
    }

    [Fact]
    public async Task AParameterSetToZeroBeforeTheFirstEvaluationIsNotItsDefault()
    {
        static string Graph(params string[] states) => $"""
            format = "icicle.animationGraph@1"
            defaultState = "{states[0]}"

            [[parameters]]
            name = "speed"
            type = "float"
            default = 0.5

            [[parameters]]
            name = "lean"
            type = "float"
            default = 0.25

            """ + string.Concat(states.Select(static s => $"\n[[states]]\nname = \"{s}\"\nclip = \"anims/idle.anim\"\n"));

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/idle.anim"] = ConstantClipBytes(AnimationCodec.TargetId("Part"), 1f),
            ["anims/one.animgraph"] = Encoding.UTF8.GetBytes(Graph("idle")),
            ["anims/two.animgraph"] = Encoding.UTF8.GetBytes(Graph("idle", "run")),
        });
        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var one = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/one.animgraph");
        var two = app.Assets.Load($"{AnimationGraphCodec.KindId}:anims/two.animgraph");
        await app.Assets.SettledAsync();
        app.Assets.ApplyPending();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        async Task<(double Speed, double Lean)> Parameters()
        {
            var state = (await client.CallAsync("animation.controller_state", new JsonObject { ["entity"] = "hero" }))!["parameters"]!;
            return (state["speed"]!.GetValue<double>(), state["lean"]!.GetValue<double>());
        }

        var hero = app.World.Spawn(
            CoreComponents.SceneId.Init("hero"),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationController.Init((AnimationControllerData.Default with { Graph = two }).WithParam(0, 0f)));
        Assert.Equal((0.0, 0.25), await Parameters());
        app.Step(0.1);
        Assert.Equal((0.0, 0.25), await Parameters());

        // A State the new graph does not have means that graph was not evaluated yet either.
        app.World.TryGet(hero, AnimationComponents.AnimationController, out var data);
        app.World.Insert(hero, AnimationComponents.AnimationController.Init(data with { Graph = one, StateIndex = 1, Param1 = 0f }));
        var before = await Parameters();
        app.Step(0.1);
        Assert.Equal((0.0, 0.25), before);
        Assert.Equal(before, await Parameters());

        // Setting one parameter leaves the others at their defaults.
        app.World.Insert(hero, AnimationComponents.AnimationController.Init(AnimationControllerData.Default with { Graph = one }));
        await client.CallAsync("animation.controller_set_param", new JsonObject { ["entity"] = "hero", ["name"] = "lean", ["value"] = 0 });
        Assert.Equal((0.5, 0.0), await Parameters());
        app.Step(0.1);
        Assert.Equal((0.5, 0.0), await Parameters());
    }
}
