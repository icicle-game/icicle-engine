using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class SchemaAndVrmTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Vec2Pair
    {
        public float X;
        public float Y;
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
    public void JsonSchemaMinimumAndMaximumCompareLargeIntegersWithoutDoubleRounding()
    {
        const long twoTo53 = 9_007_199_254_740_992L;
        const long twoTo53Plus1 = 9_007_199_254_740_993L;

        // In-memory JsonValue<long>: 2^53 vs 2^53 + 1 collapse to the same IEEE-754 double.
        var min2p53Plus1 = new JsonObject { ["type"] = "integer", ["minimum"] = twoTo53Plus1 };
        var missMin = JsonSchemaValidator.Validate(JsonValue.Create(twoTo53), min2p53Plus1);
        Assert.NotNull(missMin);
        Assert.Contains("9007199254740993", missMin.Message, StringComparison.Ordinal);
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53Plus1), min2p53Plus1));

        var max2p53 = new JsonObject { ["type"] = "integer", ["maximum"] = twoTo53 };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53Plus1), max2p53));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53), max2p53));

        // Parsed JsonElement nodes (wire JSON path).
        var parsedMinSchema = (JsonObject)JsonNode.Parse("""{"type":"integer","minimum":9007199254740993}""")!;
        Assert.NotNull(JsonSchemaValidator.Validate(JsonNode.Parse("9007199254740992"), parsedMinSchema));
        Assert.Null(JsonSchemaValidator.Validate(JsonNode.Parse("9007199254740993"), parsedMinSchema));

        // long.MaxValue - 1 vs long.MaxValue (both round to 2^63 in double).
        var minLongMax = new JsonObject { ["type"] = "integer", ["minimum"] = long.MaxValue };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(long.MaxValue - 1), minLongMax));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(long.MaxValue), minLongMax));

        var maxLongMaxMinus1 = new JsonObject { ["type"] = "integer", ["maximum"] = long.MaxValue - 1 };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(long.MaxValue), maxLongMaxMinus1));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(long.MaxValue - 1), maxLongMaxMinus1));

        // long.MaxValue vs (ulong)long.MaxValue + 1 (2^63).
        var maxLongMax = new JsonObject { ["type"] = "integer", ["maximum"] = long.MaxValue };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create((ulong)long.MaxValue + 1UL), maxLongMax));
        Assert.NotNull(JsonSchemaValidator.Validate(JsonNode.Parse("9223372036854775808"), maxLongMax));
        Assert.Null(JsonSchemaValidator.Validate(JsonNode.Parse("9223372036854775807"), maxLongMax));

        // Negative boundary: long.MinValue vs long.MinValue + 1.
        var minLongMinPlus1 = new JsonObject { ["type"] = "integer", ["minimum"] = long.MinValue + 1 };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(long.MinValue), minLongMinPlus1));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(long.MinValue + 1), minLongMinPlus1));

        // ulong.MaxValue - 1 vs ulong.MaxValue.
        var minUlongMax = new JsonObject { ["type"] = "integer", ["minimum"] = ulong.MaxValue };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(ulong.MaxValue - 1UL), minUlongMax));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(ulong.MaxValue), minUlongMax));

        // Mixed double vs exact integer: 2^63 as double exceeds long.MaxValue; 2^53 + 1 exceeds 2^53.0.
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(9_223_372_036_854_775_808.0), new JsonObject { ["maximum"] = long.MaxValue }));
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53Plus1), new JsonObject { ["maximum"] = (double)twoTo53 }));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53), new JsonObject { ["maximum"] = (double)twoTo53 }));

        // Decimal underflow number (1e-29) is still strictly greater than 0.
        var parsedTiny = JsonNode.Parse("1e-29");
        Assert.Null(JsonSchemaValidator.Validate(parsedTiny, new JsonObject { ["minimum"] = 0 }));
        Assert.NotNull(JsonSchemaValidator.Validate(parsedTiny, new JsonObject { ["maximum"] = 0 }));
        Assert.Null(JsonSchemaValidator.Validate(parsedTiny, new JsonObject { ["exclusiveMinimum"] = 0 }));
        Assert.Equal("must be > 0", JsonSchemaValidator.Validate(JsonNode.Parse("0.0"), new JsonObject { ["exclusiveMinimum"] = 0 })?.Message);
    }

    [Fact]
    public void ColumnViewGetRefMutatesInPlaceAndRejectsXorMaskedColumns()
    {
        var unmasked = ComponentDefinition.Define(
            "test.UnmaskedPair",
            ComponentSchema.Create(
                ("x", FieldSchema.F32),
                ("y", FieldSchema.F32)));
        var masked = ComponentDefinition.Define(
            "test.MaskedPair",
            ComponentSchema.Create(
                ("x", FieldSchema.F32.Default(1f)),
                ("y", FieldSchema.F32.Default(2f))));

        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
        rb.Add("test", ComponentDefinition.Kind, unmasked);
        rb.Add("test", ComponentDefinition.Kind, masked);
        using var world = new World(rb.Build());

        var e0 = world.Spawn(unmasked.Init(("x", 1.5f), ("y", -2.5f)));
        var e1 = world.Spawn(unmasked.Init(("x", 10f), ("y", 20f)));
        var eMasked = world.Spawn(masked.Init());

        world.Query(new QuerySpec([QueryTerm.Write(unmasked)])).ForEachChunk((chunk, from, to) =>
        {
            Assert.True(chunk.TryGetColumn(unmasked, out var col));
            for (var r = from; r < to; r++)
            {
                ref var pair = ref col.GetRef<Vec2Pair>(r);
                pair.X *= 2f;
                pair.Y += 5f;
            }
            Assert.Throws<IndexOutOfRangeException>(() => col.GetRef<Vec2Pair>(-1));
            Assert.Throws<IndexOutOfRangeException>(() => col.GetRef<Vec2Pair>(chunk.Capacity));
        });

        var r0 = world.Get(e0, unmasked)!;
        Assert.Equal(3f, (float)r0["x"]!);
        Assert.Equal(2.5f, (float)r0["y"]!);
        var r1 = world.Get(e1, unmasked)!;
        Assert.Equal(20f, (float)r1["x"]!);
        Assert.Equal(25f, (float)r1["y"]!);

        world.Query(new QuerySpec([QueryTerm.Read(masked)])).ForEachChunk((chunk, _, _) =>
        {
            Assert.True(chunk.TryGetColumn(masked, out var col));
            Assert.Throws<InvalidOperationException>(() => col.GetRef<Vec2Pair>(0));
        });

        Assert.True(world.Alive(eMasked));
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
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Head"))));
        var leftEye = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("LeftEye"))));
        var rightEye = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("RightEye"))));
        var leftPupil = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", leftEye)),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 1f })),
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("LeftPupil"))));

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
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Head"))));
        foreach (var eye in new[] { "LeftEye", "RightEye" })
        {
            app.World.Spawn(
                CoreComponents.ChildOf.Init(("parent", head)),
                CoreComponents.Transform.Init(),
                AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId(eye))));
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
}
