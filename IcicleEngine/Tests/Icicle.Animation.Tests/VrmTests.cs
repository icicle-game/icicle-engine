using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Vrm;

namespace Icicle.Animation.Tests;

public sealed class VrmTests
{
    private static App CreateApp(AppMode mode = AppMode.Play, MemoryAssetSource? source = null, params PluginDefinition[] extraPlugins)
    {
        var plugins = new List<PluginRef>
        {
            TransformPlugin.Instance,
            VolumePlugin.Instance,
            AnimationPlugin.Instance,
            VrmPlugin.Instance,
            InspectionPlugin.Instance,
        };
        if (source is not null)
            plugins.Add(new PluginDefinition("test.assets", register: [source]));
        foreach (var p in extraPlugins) plugins.Add(p);
        return App.Create(new AppOptions(Plugins: plugins, Mode: mode));
    }

    private static float[] IdentityMatrix() =>
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
    ];

    private static float[] ReadFloatList(object? value) => value switch
    {
        float[] fa => fa,
        object[] oa => oa.Select(static o => Convert.ToSingle(o)).ToArray(),
        _ => throw new InvalidOperationException($"Unexpected array type {value?.GetType().Name}."),
    };

    private static List<Dictionary<string, object?>> DrainMessages(World world, MessageDefinition def, ref long cursor)
    {
        var (first, end) = world.Messages.Live(def);
        var from = Math.Max(cursor, first);
        var list = world.Messages.Read(def, from, end).ToList();
        cursor = end;
        return list;
    }

    private static App CreateVrmApp(MemoryAssetSource? source = null)
    {
        var plugins = new List<PluginRef>
        {
            TransformPlugin.Instance,
            AnimationPlugin.Instance,
            VrmPlugin.Instance,
        };
        if (source is not null)
            plugins.Add(new PluginDefinition("test.vrm.assets", register: [source]));
        return App.Create(new AppOptions(Plugins: plugins, Mode: AppMode.Play));
    }

    [Fact]
    public async Task VrmExpressionsLookAtAndSpringBoneWithColliderWorkEndToEnd()
    {
        var vrmJson = new JsonObject
        {
            ["nodes"] = new JsonArray("Head", "Face", "Hair0", "Hair1", "Col"),
            ["materials"] = new JsonArray("MatFace"),
            ["VRMC_vrm"] = new JsonObject
            {
                ["humanoid"] = new JsonObject
                {
                    ["humanBones"] = new JsonObject
                    {
                        ["head"] = new JsonObject { ["node"] = 0 },
                    },
                },
                ["expressions"] = new JsonObject
                {
                    ["preset"] = new JsonObject
                    {
                        ["happy"] = new JsonObject
                        {
                            ["isBinary"] = true,
                            ["overrideBlink"] = "block",
                            ["morphTargetBinds"] = new JsonArray(
                                new JsonObject { ["node"] = 1, ["index"] = 0, ["weight"] = 1.0 }),
                        },
                        ["blink"] = new JsonObject
                        {
                            ["overrideBlink"] = "block", // self-category override ignored
                            ["morphTargetBinds"] = new JsonArray(
                                new JsonObject { ["node"] = 1, ["index"] = 1, ["weight"] = 1.0 }),
                        },
                    },
                    ["custom"] = new JsonObject
                    {
                        ["sparkle"] = new JsonObject
                        {
                            ["morphTargetBinds"] = new JsonArray(
                                new JsonObject { ["node"] = 1, ["index"] = 2, ["weight"] = 0.8 }),
                        },
                    },
                },
                ["lookAt"] = new JsonObject
                {
                    ["type"] = "expression",
                    ["offsetFromHeadBone"] = new JsonArray(0, 0, 0),
                    ["rangeMapHorizontalOuter"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 1 },
                    ["rangeMapVerticalUp"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 1 },
                    ["rangeMapVerticalDown"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 1 },
                },
            },
            ["VRMC_springBone"] = new JsonObject
            {
                ["colliders"] = new JsonArray(
                    new JsonObject
                    {
                        ["node"] = 4,
                        ["shape"] = new JsonObject
                        {
                            ["sphere"] = new JsonObject { ["offset"] = new JsonArray(0, 0, 0), ["radius"] = 0.5 },
                        },
                    }),
                ["colliderGroups"] = new JsonArray(
                    new JsonObject { ["colliders"] = new JsonArray(0) }),
                ["springs"] = new JsonArray(
                    new JsonObject
                    {
                        ["colliderGroups"] = new JsonArray(0),
                        ["joints"] = new JsonArray(
                            new JsonObject { ["node"] = 2, ["stiffness"] = 0.2, ["gravityPower"] = 1.0, ["gravityDir"] = new JsonArray(0, -1, 0), ["dragForce"] = 0.1, ["hitRadius"] = 0.1 },
                            new JsonObject { ["node"] = 3 }),
                    }),
            },
        };

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["avatars/hero.vrm"] = Encoding.UTF8.GetBytes(vrmJson.ToJsonString()),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var vh = app.Assets.Load($"{VrmPlugin.VrmKind.Id}:avatars/hero.vrm");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var data = app.Assets.GetData<VrmModelData>(vh)!;
        Assert.Equal(VrmComponents.PresetExpressions.Count + 1, data.Expressions.Count);

        // EvaluateExpressions: happy isBinary (0.6 -> 1.0) and blocks blink (0.8 -> 0.0).
        var raw = new float[VrmComponents.MaxExpressions];
        raw[0] = 0.6f; // happy
        raw[10] = 0.8f; // blink (index 10 in PresetExpressions)
        var evaluated = VrmPlugin.EvaluateExpressions(data, raw);
        Assert.Equal(1f, evaluated[0], 4);
        Assert.Equal(0f, evaluated[10], 4);

        // Without happy, blink ignores its own self-category override.
        raw[0] = 0.0f;
        evaluated = VrmPlugin.EvaluateExpressions(data, raw);
        Assert.Equal(0.8f, evaluated[10], 4);

        // Live world: LookAt (expression), ExpressionsSystem -> MorphWeights, and SpringBone + sphere collider.
        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            VrmComponents.Model.Init(("vrm", vh)),
            VrmComponents.Expressions.Init(),
            VrmComponents.LookAt.Init(("mode", "point"), ("point", new[] { 10f, 0f, 10f })));

        var head = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Head"))));

        var face = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Face"))),
            RigComponents.MorphWeights.Init());

        var hair0 = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 1f, 0f })),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Hair0"))));

        var hair1 = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", hair0)),
            CoreComponents.Transform.Init(("translation", new[] { 1f, 0f, 0f })),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Hair1"))));

        _ = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(("translation", new[] { 0.8f, 0.3f, 0f })),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Col"))));

        VrmPlugin.SetExpression(app.World, root, "happy", 0.9f);
        VrmPlugin.SetExpression(app.World, root, "blink", 0.9f);

        for (var i = 0; i < 6; i++) app.Step(1.0 / 60.0);

        // MorphWeights[0] (happy) driven to 1, MorphWeights[1] (blink) blocked to 0.
        var mw = ReadFloatList(app.World.Get(face, RigComponents.MorphWeights)!["weights"]);
        Assert.Equal(1f, mw[0], 3);
        Assert.Equal(0f, mw[1], 3);

        // LookAt expression mode set lookLeft (index 15, yaw > 0 for point (10, 0, 10) => 45 deg => 0.5).
        var exprW = ReadFloatList(app.World.Get(root, VrmComponents.Expressions)!["weights"]);
        Assert.Equal(0.5f, exprW[15], 2);

        // SpringBone swung hair1 down under gravity and updated its GlobalTransform; collider prevents penetration.
        var hair1Global = (float[])app.World.Get(hair1, CoreComponents.GlobalTransform)!["matrix"]!;
        var tip = new Vector3(hair1Global[3], hair1Global[7], hair1Global[11]);
        Assert.True(tip.Y < 0.999f, $"Expected hair tip to swing downward under gravity, got Y={tip.Y}");
        var distToCol = Vector3.Distance(tip, new Vector3(0.8f, 0.3f, 0f));
        Assert.True(distToCol >= 0.59f, $"Expected collider (r=0.5 + hit=0.1) to keep tip outside, got dist={distToCol}");
    }

    [Fact]
    public async Task VrmLookAtBoneEntityAndPointModesUpdateEyeTransformsAndSubtree()
    {
        var vrmJson = new JsonObject
        {
            ["nodes"] = new JsonArray("Head", "LeftEye", "RightEye", "LeftPupil"),
            ["materials"] = new JsonArray(),
            ["lookAtRest"] = new JsonObject
            {
                ["head"] = new JsonArray(0, 0, 0, 1),
                ["leftEye"] = new JsonObject
                {
                    ["local"] = new JsonArray(0, 0, 0, 1),
                    ["parent"] = new JsonArray(0, 0, 0, 1),
                },
                ["rightEye"] = new JsonObject
                {
                    ["local"] = new JsonArray(0, 0, 0, 1),
                    ["parent"] = new JsonArray(0, 0, 0, 1),
                },
            },
            ["VRMC_vrm"] = new JsonObject
            {
                ["humanoid"] = new JsonObject
                {
                    ["humanBones"] = new JsonObject
                    {
                        ["head"] = new JsonObject { ["node"] = 0 },
                        ["leftEye"] = new JsonObject { ["node"] = 1 },
                        ["rightEye"] = new JsonObject { ["node"] = 2 },
                    },
                },
                ["lookAt"] = new JsonObject
                {
                    ["type"] = "bone",
                    ["offsetFromHeadBone"] = new JsonArray(0, 0, 0),
                    ["rangeMapHorizontalInner"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 20 },
                    ["rangeMapHorizontalOuter"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 40 },
                    ["rangeMapVerticalDown"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 30 },
                    ["rangeMapVerticalUp"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 30 },
                },
            },
        };

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["avatars/eyes.vrm"] = Encoding.UTF8.GetBytes(vrmJson.ToJsonString()),
        });

        await using var app = CreateVrmApp(mem);
        await app.StartAsync();
        var vh = app.Assets.Load($"{VrmPlugin.VrmKind.Id}:avatars/eyes.vrm");
        await app.Assets.SettledAsync();

        var target = app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 10f })));
        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            VrmComponents.Model.Init(("vrm", vh)),
            VrmComponents.Expressions.Init(),
            VrmComponents.LookAt.Init(("mode", "entity"), ("target", target)));
        var head = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Head"))));
        var leftEye = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("LeftEye"))));
        var rightEye = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("RightEye"))));
        var leftPupil = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", leftEye)),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 1f })),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("LeftPupil"))));

        app.Step(1.0 / 60.0);

        // Target at (10, 0, 10) => yaw = +45 deg, pitch = 0 deg.
        // Left eye uses outer map (45/90 * 40 = +20 deg); right eye uses inner map (45/90 * 20 = +10 deg).
        var expectedLeft = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 20f * MathF.PI / 180f);
        var expectedRight = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 10f * MathF.PI / 180f);

        var leftRot = (float[])app.World.Get(leftEye, CoreComponents.Transform)!["rotation"]!;
        var rightRot = (float[])app.World.Get(rightEye, CoreComponents.Transform)!["rotation"]!;
        Assert.Equal(expectedLeft.Y, leftRot[1], 5);
        Assert.Equal(expectedLeft.W, leftRot[3], 5);
        Assert.Equal(expectedRight.Y, rightRot[1], 5);
        Assert.Equal(expectedRight.W, rightRot[3], 5);

        // Subtree global transform of LeftPupil reflects +20 deg yaw about Y.
        var pupilMat = (float[])app.World.Get(leftPupil, CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.Equal(MathF.Sin(20f * MathF.PI / 180f), pupilMat[3], 5);
        Assert.Equal(MathF.Cos(20f * MathF.PI / 180f), pupilMat[11], 5);

        // Switch to point mode targeting directly above-forward (0, 10, 10) => pitch = -45 deg => -15 deg about X.
        app.World.Insert(root, VrmComponents.LookAt.Init(("mode", "point"), ("point", new[] { 0f, 10f, 10f })));
        app.Step(1.0 / 60.0);
        var expectedPitch = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -15f * MathF.PI / 180f);
        leftRot = (float[])app.World.Get(leftEye, CoreComponents.Transform)!["rotation"]!;
        Assert.Equal(expectedPitch.X, leftRot[0], 5);
        Assert.Equal(0f, leftRot[1], 5);
        Assert.Equal(expectedPitch.W, leftRot[3], 5);

        // Entity mode without a target Entity fails the Step instead of silently skipping the model.
        app.World.Remove(root, VrmComponents.LookAt);
        app.World.Insert(root, VrmComponents.LookAt.Init(("mode", "entity")));
        var ex = Assert.ThrowsAny<Exception>(() => app.Step(1.0 / 60.0));
        Assert.Contains("no target Entity", ex.ToString());
    }

    [Theory]
    [InlineData("bone")]
    [InlineData("expression")]
    public async Task VrmLookAtWithNonFinitePointFailsTheStep(string lookAtType)
    {
        var vrmJson = new JsonObject
        {
            ["nodes"] = new JsonArray("Head", "LeftEye", "RightEye"),
            ["materials"] = new JsonArray(),
            ["VRMC_vrm"] = new JsonObject
            {
                ["humanoid"] = new JsonObject
                {
                    ["humanBones"] = new JsonObject
                    {
                        ["head"] = new JsonObject { ["node"] = 0 },
                        ["leftEye"] = new JsonObject { ["node"] = 1 },
                        ["rightEye"] = new JsonObject { ["node"] = 2 },
                    },
                },
                ["lookAt"] = new JsonObject { ["type"] = lookAtType },
            },
        };
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["avatars/eyes.vrm"] = Encoding.UTF8.GetBytes(vrmJson.ToJsonString()),
        });

        await using var app = CreateVrmApp(mem);
        await app.StartAsync();
        var vh = app.Assets.Load($"{VrmPlugin.VrmKind.Id}:avatars/eyes.vrm");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            VrmComponents.Model.Init(("vrm", vh)),
            VrmComponents.Expressions.Init(),
            VrmComponents.LookAt.Init(("mode", "point"), ("point", new[] { float.NaN, 0f, 10f })));
        var head = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Head"))));
        foreach (var eye in new[] { "LeftEye", "RightEye" })
        {
            app.World.Spawn(
                CoreComponents.ChildOf.Init(("parent", head)),
                CoreComponents.Transform.Init(),
                RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId(eye))));
        }

        var ex = Assert.Throws<InvalidOperationException>(() => app.Step(1.0 / 60.0));
        Assert.Contains($"VRM LookAt on {root}", ex.Message);
        Assert.Contains("point", ex.Message);
    }

    [Fact]
    public async Task VrmSpringBoneRespectsXorDefaultGravityDirCapsuleColliderCenterSpaceAndChainStatus()
    {
        await using var app = CreateVrmApp();
        await app.StartAsync();

        var model = app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 2f, 0f, 0f })));
        var root = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", model)),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 1f, 0f })));
        var mid = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(("translation", new[] { 0.5f, 0f, 0f })));
        var tip = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", mid)),
            CoreComponents.Transform.Init(("translation", new[] { 0.5f, 0f, 0f })));

        // Omit gravityDir so SpringJoint uses XOR default (0, -1, 0).
        app.World.Insert(root, VrmComponents.SpringJoint.Init(
            ("next", tip),
            ("stiffness", 0.1f),
            ("gravityPower", 2.0f),
            ("dragForce", 0.1f),
            ("hitRadius", 0.1f)));
        app.World.Insert(root, VrmComponents.SpringChain.Init(
            ("root", root),
            ("model", model),
            ("space", "center"),
            ("center", model),
            ("colliderGroups", 1u)));

        // Scaled capsule collider blocking downward swing under the tip.
        var col = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", model)),
            CoreComponents.Transform.Init(
                ("translation", new[] { 0.9f, 0.5f, 0f }),
                ("scale", new[] { 2f, 2f, 2f })),
            VrmComponents.SpringCollider.Init(
                ("model", model),
                ("groups", 1u),
                ("shape", "capsule"),
                ("offset", new[] { 0f, 0f, -0.25f }),
                ("tail", new[] { 0f, 0f, 0.25f }),
                ("radius", 0.2f)));

        // Duplicate chain referencing the same root should be marked "duplicate".
        var dupChain = app.World.Spawn(
            VrmComponents.SpringChain.Init(("root", root), ("model", model)));

        // Nested chain rooted at a child of tip (so tip stays the end of the active chain) is marked "nested".
        var subRoot = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", tip)),
            CoreComponents.Transform.Init(("translation", new[] { 0f, -0.25f, 0f })));
        var nestedTip = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", subRoot)),
            CoreComponents.Transform.Init(("translation", new[] { 0f, -0.5f, 0f })));
        app.World.Insert(subRoot, VrmComponents.SpringJoint.Init(("next", nestedTip)));
        var nestedChain = app.World.Spawn(
            VrmComponents.SpringChain.Init(("root", subRoot), ("model", model)));

        // Invalid chain whose joint next is not a descendant.
        var orphan = app.World.Spawn(CoreComponents.Transform.Init());
        var badRoot = app.World.Spawn(
            CoreComponents.Transform.Init(),
            VrmComponents.SpringJoint.Init(("next", orphan)),
            VrmComponents.SpringChain.Init(("root", Entity.None), ("model", model)));
        app.World.Insert(badRoot, VrmComponents.SpringChain.Init(("root", badRoot), ("model", model)));

        for (var i = 0; i < 8; i++) app.Step(1.0 / 60.0);

        // Capsule SpringColliderWorld transforms offset, tail, and scales radius by 2.
        var cw = app.World.Get(col, VrmComponents.SpringColliderWorld)!;
        var cwFrom = (float[])cw["from"]!;
        var cwTo = (float[])cw["to"]!;
        Assert.Equal([2.9f, 0.5f, -0.5f], cwFrom.Select(static v => MathF.Round(v, 4)).ToArray());
        Assert.Equal([2.9f, 0.5f, 0.5f], cwTo.Select(static v => MathF.Round(v, 4)).ToArray());
        Assert.Equal(0.4f, (float)cw["radius"]!, 5);

        // Active chain swung downward because XOR default gravityDir = (0, -1, 0) was applied,
        // and stayed outside the capsule (radius 0.4 + hitRadius 0.1 = 0.5).
        var tipMat = (float[])app.World.Get(tip, CoreComponents.GlobalTransform)!["matrix"]!;
        var tipPos = new Vector3(tipMat[3], tipMat[7], tipMat[11]);
        Assert.True(tipPos.Y < 0.99f, $"Expected downward swing under default gravityDir, got Y={tipPos.Y}");
        var distToAxis = MathF.Sqrt(MathF.Pow(tipPos.X - 2.9f, 2) + MathF.Pow(tipPos.Y - 0.5f, 2));
        Assert.True(distToAxis >= 0.495f, $"Expected capsule push-out >= 0.5, got {distToAxis}");

        // Center-space tail stored relative to model translation (2, 0, 0).
        var jointTail = (float[])app.World.Get(root, VrmComponents.SpringJoint)!["tail"]!;
        Assert.Equal(tipPos.X - 2f, jointTail[0], 3);
        Assert.Equal(tipPos.Y, jointTail[1], 3);
        Assert.Equal(tipPos.Z, jointTail[2], 3);

        // Chain status values.
        Assert.Equal("active", (string)app.World.Get(root, VrmComponents.SpringChain)!["status"]!);
        Assert.Equal("duplicate", (string)app.World.Get(dupChain, VrmComponents.SpringChain)!["status"]!);
        Assert.Equal("nested", (string)app.World.Get(nestedChain, VrmComponents.SpringChain)!["status"]!);
        Assert.Equal("invalid", (string)app.World.Get(badRoot, VrmComponents.SpringChain)!["status"]!);
    }

    [Fact]
    public async Task VrmSpringBoneWithNonFiniteJointParameterFailsTheStepAndKeepsItsTail()
    {
        await using var app = CreateVrmApp();
        await app.StartAsync();

        var root = app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 0f, 1f, 0f })));
        var tip = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(("translation", new[] { 0.5f, 0f, 0f })));
        app.World.Insert(root, VrmComponents.SpringJoint.Init(("next", tip), ("stiffness", 0.1f), ("gravityPower", 2.0f)));
        app.World.Insert(root, VrmComponents.SpringChain.Init(("root", root), ("model", root)));
        for (var i = 0; i < 4; i++) app.Step(1.0 / 60.0);

        var joint = app.World.Get(root, VrmComponents.SpringJoint)!;
        var tail = (float[])joint["tail"]!;
        var prevTail = (float[])joint["prevTail"]!;
        Assert.NotEqual([0f, 0f, 0f], tail);

        joint["stiffness"] = float.NaN;
        app.World.Insert(root, VrmComponents.SpringJoint, joint);
        var ex = Assert.Throws<InvalidOperationException>(() => app.Step(1.0 / 60.0));

        Assert.Contains($"VRM Spring Bone on {root}", ex.Message);
        Assert.Contains("stiffness", ex.Message);
        var after = app.World.Get(root, VrmComponents.SpringJoint)!;
        Assert.Equal(tail, (float[])after["tail"]!);
        Assert.Equal(prevTail, (float[])after["prevTail"]!);
    }

    [Fact]
    public async Task ASpringJointMadeByHandSwingsLikeOneAVrmFileGivesNoNumbersFor()
    {
        await using var app = CreateVrmApp();
        await app.StartAsync();

        var joint = app.World.Get<VrmSpringJoint>(app.World.Spawn(new VrmSpringJoint()));

        Assert.Equal((1f, 0f, 0.5f, 0f), (joint.Stiffness, joint.GravityPower, joint.DragForce, joint.HitRadius));
    }

    [Fact]
    public async Task AnimationLayersBringTheirPlayerAndLookAtBringsItsModel()
    {
        await using var app = CreateVrmApp();
        await app.StartAsync();

        Assert.True(app.World.Has<AnimationPlayer>(app.World.Spawn(new AnimationLayers())));
        Assert.True(app.World.Has<VrmModel>(app.World.Spawn(new VrmLookAt())));
    }
}
