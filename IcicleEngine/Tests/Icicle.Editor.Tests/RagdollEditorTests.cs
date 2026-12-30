using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Viewport;
using Icicle.Physics;

namespace Icicle.Editor.Tests;

/// <summary>What the Editor does for the Ragdoll of a figure: it finds the parts by the names of the Joints.</summary>
public sealed class RagdollEditorTests
{
    private const float Degree = MathF.PI / 180f;

    // The Components alone: the Editor reads and writes them, and no physics runs.
    private static readonly PluginDefinition Physics = new("icicle.physicsWithoutSteps", register:
    [
        Ragdoll.Definition, RagdollPart.Definition, RagdollState.Definition, StepPoses.Definition, Velocity.Definition,
        RigidBody.Definition, Collider.Definition, PhysicsHandle.Definition, CharacterController.Definition, CharacterMove.Definition, CharacterState.Definition, PhysicsJoint.Definition,
        PhysicsComponents.ConvexHull, RigidBody2D.Definition, Velocity2D.Definition, Collider2D.Definition,
    ]);

    /// <summary>A figure that looks along -Z with its arms down, by name, parent and place under the parent.</summary>
    private static readonly (string Name, string Parent, Vector3 At)[] Hanging =
    [
        ("hips", "figure", new(0f, 0.86f, 0f)), ("torso", "hips", new(0f, 0.06f, 0f)), ("head", "torso", new(0f, 0.56f, 0f)), ("visor", "head", default),
        ("left_arm", "torso", new(-0.225f, 0.455f, 0f)), ("left_forearm", "left_arm", new(0f, -0.26f, 0f)),
        ("right_arm", "torso", new(0.225f, 0.455f, 0f)), ("right_forearm", "right_arm", new(0f, -0.26f, 0f)),
        ("left_leg", "hips", new(-0.09f, -0.05f, 0f)), ("left_shin", "left_leg", new(0f, -0.39f, 0f)),
        ("right_leg", "hips", new(0.09f, -0.05f, 0f)), ("right_shin", "right_leg", new(0f, -0.39f, 0f)),
    ];

    /// <summary>A figure as modelling programs export it: it looks along +Z, with its arms stretched out.</summary>
    private static readonly (string Name, string Parent, Vector3 At)[] Stretched =
    [
        ("mixamorig:Hips", "figure", new(0f, 1f, 0f)), ("mixamorig:Spine", "mixamorig:Hips", new(0f, 0.1f, 0f)), ("mixamorig:Spine1", "mixamorig:Spine", new(0f, 0.12f, 0f)),
        ("mixamorig:Neck", "mixamorig:Spine1", new(0f, 0.28f, 0f)), ("mixamorig:Head", "mixamorig:Neck", new(0f, 0.1f, 0f)), ("mixamorig:HeadTop_End", "mixamorig:Head", new(0f, 0.2f, 0f)),
        ("mixamorig:LeftShoulder", "mixamorig:Spine1", new(0.06f, 0.22f, 0f)), ("mixamorig:LeftArm", "mixamorig:LeftShoulder", new(0.12f, 0f, 0f)),
        ("mixamorig:LeftForeArm", "mixamorig:LeftArm", new(0.28f, 0f, 0f)), ("mixamorig:LeftHand", "mixamorig:LeftForeArm", new(0.25f, 0f, 0f)),
        ("mixamorig:RightShoulder", "mixamorig:Spine1", new(-0.06f, 0.22f, 0f)), ("mixamorig:RightArm", "mixamorig:RightShoulder", new(-0.12f, 0f, 0f)),
        ("mixamorig:RightForeArm", "mixamorig:RightArm", new(-0.28f, 0f, 0f)), ("mixamorig:RightHand", "mixamorig:RightForeArm", new(-0.25f, 0f, 0f)),
        ("mixamorig:LeftUpLeg", "mixamorig:Hips", new(0.1f, -0.05f, 0f)), ("mixamorig:LeftLeg", "mixamorig:LeftUpLeg", new(0f, -0.42f, 0f)), ("mixamorig:LeftFoot", "mixamorig:LeftLeg", new(0f, -0.43f, 0f)),
        ("mixamorig:RightUpLeg", "mixamorig:Hips", new(-0.1f, -0.05f, 0f)), ("mixamorig:RightLeg", "mixamorig:RightUpLeg", new(0f, -0.42f, 0f)), ("mixamorig:RightFoot", "mixamorig:RightLeg", new(0f, -0.43f, 0f)),
    ];

    private static JsonObject At(Vector3 at) => new() { ["translation"] = new JsonArray(at.X, at.Y, at.Z) };

    private static async Task<RealAppRig> ShowAsync((string Name, string Parent, Vector3 At)[] joints, params string[] meshes)
    {
        var rig = new RealAppRig(Physics);
        var panel = new HierarchyPanel(new HierarchyPanelOptions(
            rig.Selection, rig.Main, rig.Game, () => rig.Main, () => rig.Surface, rig.Menus,
            static () => Task.FromResult(new EntityAddPoint((100, 100), (1, 2, 3))), static () => { }, static () => { }, rig.Services.Toast,
            static () => new CorePanelTestHarness.MemoryLayoutStore()));
        await rig.StartAsync();
        await rig.SpawnAsync("figure", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.AnimationPlayer"] = new JsonObject() });
        foreach (var (name, parent, at) in joints)
        {
            var components = new JsonObject { ["icicle.Transform"] = At(at) };
            if (meshes.Contains(name)) components["icicle.MeshRenderer"] = new JsonObject();
            await rig.SpawnAsync(name, components, parent);
        }
        rig.Show((PanelIds.Hierarchy, panel));
        await rig.SettleAsync();
        rig.Selection.Set(["figure"], "figure");
        return rig;
    }

    private static async Task<RagdollPart?> PartAsync(RealAppRig rig, string joint)
    {
        await rig.Main.CurrentAsync();
        return rig.World().TryGet(new Entity(rig.Main.LastIndex!.EntityOf(joint)!.Value), out RagdollPart part) ? part : null;
    }

    private static void Near(Vector3 expected, Vector3 actual) => Assert.True(Vector3.Distance(expected, actual) < 0.002f, $"{actual} is not {expected}");

    [Fact]
    public async Task BuildingARagdollGivesEveryLimbAPartAndUndoTakesAllAwayInOneStep()
    {
        await using var rig = await ShowAsync(Hanging);

        await rig.RunAsync("entity.build-ragdoll");

        var parts = new Dictionary<string, RagdollPart>();
        foreach (var (name, _, _) in Hanging)
        {
            if (await PartAsync(rig, name) is { } part) parts[name] = part;
        }
        Assert.Equal(Hanging.Select(static j => j.Name).Where(static n => n != "visor"), parts.Keys);
        Assert.NotNull(await rig.ComponentAsync("figure", "icicle.Ragdoll"));

        Assert.InRange(parts.Values.Sum(static p => p.Mass), 65f, 75f);
        var thigh = parts["left_leg"];
        Assert.Equal((-30f, 110f, 35f, 25f), (MathF.Round(thigh.BendMin / Degree), MathF.Round(thigh.BendMax / Degree), MathF.Round(thigh.Side / Degree), MathF.Round(thigh.Twist / Degree)));
        // The caps reach from one Joint to the next, and the legs do not touch each other.
        Near(new Vector3(0f, -0.39f, 0f), thigh.To + thigh.From);
        Assert.InRange(thigh.Radius, 0.05f, 0.09f);
        Near(Vector3.UnitX, thigh.Axis);
        Near(Vector3.Zero, parts["hips"].From + parts["hips"].To with { Y = -parts["hips"].From.Y });
        Assert.All(parts.Values, static p => Assert.True(MathF.Abs(p.Rest.W) > 0.9999f));

        await rig.DoAsync(() => rig.Undo.UndoAsync());
        foreach (var (name, _, _) in Hanging) Assert.Null(await PartAsync(rig, name));
        Assert.Null(await rig.ComponentAsync("figure", "icicle.Ragdoll"));
    }

    [Fact]
    public async Task AFigureWithItsArmsStretchedOutRestsWithThemDownAndBendsItsElbowsForward()
    {
        await using var rig = await ShowAsync(Stretched);

        await rig.RunAsync("entity.build-ragdoll");

        string[] with = ["Hips", "Spine", "Head", "LeftArm", "LeftForeArm", "RightArm", "RightForeArm", "LeftUpLeg", "LeftLeg", "RightUpLeg", "RightLeg"];
        foreach (var (name, _, _) in Stretched) Assert.Equal(with.Contains(name["mixamorig:".Length..]), await PartAsync(rig, name) is not null);

        async Task<RagdollPart> Of(string name) => (await PartAsync(rig, "mixamorig:" + name))!.Value;
        var (hips, spine, arm, forearm, shin) = (await Of("Hips"), await Of("Spine"), await Of("LeftArm"), await Of("LeftForeArm"), await Of("RightLeg"));
        // Turned to look along -Z, as the angles count: the left hand of the figure is on the side of -X.
        var hung = hips.Rest * spine.Rest * arm.Rest;
        Near(-Vector3.UnitY, Vector3.Normalize(Vector3.Transform(arm.To, hung)));
        Near(Vector3.UnitX, Vector3.Transform(arm.Axis, hung));
        var bent = hung * forearm.Rest * Quaternion.CreateFromAxisAngle(forearm.Axis, 90f * Degree);
        Near(-Vector3.UnitZ, Vector3.Normalize(Vector3.Transform(forearm.To, bent)));
        // A knee bends the other way: the most it bends brings the foot behind the figure.
        var knee = hips.Rest * (await Of("RightUpLeg")).Rest * shin.Rest * Quaternion.CreateFromAxisAngle(shin.Axis, shin.BendMin);
        Assert.True(Vector3.Transform(shin.To, knee).Z > 0.1f);
    }

    [Fact]
    public async Task AJointWithAMeshGetsThePartThatFillsIt()
    {
        await using var rig = await ShowAsync(Hanging, "torso");
        rig.Faked["render.bounds"] = static _ => new JsonObject { ["min"] = new JsonArray(-0.2, 0.92, -0.1), ["max"] = new JsonArray(0.2, 1.42, 0.1) };

        await rig.RunAsync("entity.build-ragdoll");

        var torso = (await PartAsync(rig, "torso"))!.Value;
        Assert.Equal(0.15f, torso.Radius, 3);
        Near(new Vector3(0f, 0.15f, 0f), torso.From);
        Near(new Vector3(0f, 0.35f, 0f), torso.To);
    }

    [Fact]
    public async Task TheHeadOfASkinnedFigureReachesToTheTopOfItsSkin()
    {
        await using var rig = await ShowAsync([.. Hanging, ("skin", "figure", default)], "skin");
        // The head Joint is at a height of 1.48.
        rig.Faked["render.bounds"] = static _ => new JsonObject { ["min"] = new JsonArray(-0.4, 0, -0.1), ["max"] = new JsonArray(0.4, 1.78, 0.1) };

        await rig.RunAsync("entity.build-ragdoll");

        var head = (await PartAsync(rig, "head"))!.Value;
        Assert.Equal(0.3f, head.To.Y + head.Radius, 3);
    }

    [Fact]
    public async Task OnlyWhatAClipMovesIsAJointAndTheFeetSayWhereAFigureLooks()
    {
        // It looks along +Z, but calls the side left that a viewer in front of it does.
        (string Name, string Parent, Vector3 At)[] joints =
        [
            ("hips", "figure", new(0f, 1f, 0f)), ("chest", "hips", new(0f, 0.3f, 0f)),
            ("arm_l_upper", "chest", new(-0.3f, 0.1f, 0f)), ("arm_l_lower", "arm_l_upper", new(-0.38f, 0f, 0f)),
            ("leg_l_thigh", "hips", new(-0.2f, 0f, 0f)), ("leg_l_shin", "leg_l_thigh", new(0f, -0.48f, 0f)), ("leg_l_foot", "leg_l_shin", new(0f, -0.48f, 0f)), ("leg_l_toe", "leg_l_foot", new(0f, 0f, 0.1f)),
        ];
        await using var rig = await ShowAsync(joints);
        foreach (var (name, _, _) in joints) rig.World().Insert(new Entity(rig.Main.LastIndex!.EntityOf(name)!.Value), new AnimationTarget());
        await rig.SpawnAsync("arm_l_upper_joint", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.MeshRenderer"] = new JsonObject() }, "arm_l_upper");
        await rig.SpawnAsync("arm_l_upper_mesh", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.MeshRenderer"] = new JsonObject() }, "arm_l_upper");
        rig.Faked["render.bounds"] = static given => given["entities"]!.AsArray().Count == 2
            ? new JsonObject { ["min"] = new JsonArray(-0.64, 1.35, -0.05), ["max"] = new JsonArray(-0.24, 1.45, 0.05) } : null;
        await rig.SettleAsync();

        await rig.RunAsync("entity.build-ragdoll");

        var lower = (await PartAsync(rig, "arm_l_lower"))!.Value;
        Assert.Null(await PartAsync(rig, "arm_l_upper_joint"));
        var upper = (await PartAsync(rig, "arm_l_upper"))!.Value;
        Assert.Equal(0.05f, upper.Radius, 3);
        Near(new Vector3(-0.29f, 0f, 0f), upper.To);
        var (hips, thigh, shin) = ((await PartAsync(rig, "hips"))!.Value, (await PartAsync(rig, "leg_l_thigh"))!.Value, (await PartAsync(rig, "leg_l_shin"))!.Value);
        Near(-Vector3.UnitX, shin.Axis);
        Near(-Vector3.UnitZ, Vector3.Transform(Vector3.UnitZ, hips.Rest));
        Near(-Vector3.UnitY, Vector3.Normalize(Vector3.Transform(lower.To, hips.Rest * (await PartAsync(rig, "chest"))!.Value.Rest * upper.Rest * lower.Rest)));
        Assert.True(thigh.BendMax > -thigh.BendMin);
    }

    [Fact]
    public async Task ARagdollIsOnlyBuiltForAnAnimationPlayerWithJointsItKnows()
    {
        await using var rig = await ShowAsync([("wing", "figure", default), ("tail", "wing", default)]);
        Assert.Contains("hips", (await rig.TryAsync("entity.build-ragdoll")).Message, StringComparison.Ordinal);
        Assert.Null(await rig.ComponentAsync("figure", "icicle.Ragdoll"));

        rig.Selection.Set(["wing"], "wing");
        var build = rig.Registry.Get("entity.build-ragdoll")!;
        Assert.Equal("Requires an entity with an Animation Player", build.Enabled!(rig.Registry.CreateContext(CommandSource.ContextMenu, interactive: true))?.Invoke(MessageCatalog.EnUs));
    }

    /// <summary>The Viewport of an App with these Entities, each a root unless it names a parent.</summary>
    private static async Task<RealAppRig> ShowInViewportAsync(params (string Id, string? Parent, JsonObject Components)[] entities)
    {
        var rig = new RealAppRig(Physics);
        var panel = new ViewportPanel(new ViewportPanelOptions(
            rig.Play, rig.Selection, () => rig.Surface, () => { }, () => { }, new CorePanelTestHarness.StubFeed()));
        await rig.StartAsync();
        foreach (var (id, parent, components) in entities) await rig.SpawnAsync(id, components, parent);
        rig.Show((PanelIds.Viewport, panel));
        await rig.UntilAsync(() => panel.State().Viewports[0].Camera is not null);
        return rig;
    }

    /// <summary>What the Viewport draws once <paramref name="id"/> is selected: every line, and every arc by eight of its points.</summary>
    private static async Task<Vector3[][]> DrawnAsync(RealAppRig rig, string id)
    {
        rig.Selection.Set([id], id);
        await rig.SettleAsync();
        var last = rig.Sent("render.debug_draw").LastOrDefault(static p => p["layer"]!.GetValue<string>() == "editor.volumes:main");
        static Vector3 V(JsonNode? n) => new((float)n![0]!.GetValue<double>(), (float)n[1]!.GetValue<double>(), (float)n[2]!.GetValue<double>());
        return [.. (last?["shapes"] as JsonArray ?? []).Select(static s => s!["points"] is JsonArray points
            ? points.Select(V).ToArray()
            : Enumerable.Range(0, 9).Select(i =>
            {
                var (start, end) = (s["start"]!.GetValue<double>(), s["end"]!.GetValue<double>());
                var (sin, cos) = MathF.SinCos((float)(start + (end - start) * i / 8.0));
                return V(s["center"]) + V(s["x"]) * cos + V(s["y"]) * sin;
            }).ToArray())];
    }

    private static (Vector3 Min, Vector3 Max) BoxOf(IEnumerable<Vector3[]> lines) =>
        (lines.SelectMany(static l => l).Aggregate(Vector3.Min), lines.SelectMany(static l => l).Aggregate(Vector3.Max));

    [Theory]
    [InlineData("""{ "shape": "box", "halfExtents": [1, 2, 3] }""", 2, 2, 4, 6)]
    [InlineData("""{ "shape": "sphere", "radius": 0.5 }""", 1, 1, 1, 1)]
    [InlineData("""{ "shape": "capsule", "radius": 0.5, "halfHeight": 1 }""", 1, 0.5, 2.5, 0.5)]
    [InlineData("""{ "shape": "cylinder", "radius": 0.5, "halfHeight": 1 }""", 1, 0.5, 2, 0.5)]
    [InlineData("""{ "shape": "convexHull" }""", 2, 2, 2, 2)]
    public async Task TheColliderOfTheSelectedEntityIsDrawnAsLargeAsItsBodyIs(string collider, float across, float x, float y, float z)
    {
        await using var rig = await ShowInViewportAsync(
            ("crate", null, new JsonObject
            {
                ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(10, 0, 0), ["scale"] = new JsonArray(across, 2, across) },
                ["icicle.Collider"] = JsonNode.Parse(collider),
                ["icicle.ConvexHull"] = new JsonArray([.. from a in new[] { -1, 1 } from b in new[] { -1, 1 } from c in new[] { -1, 1 } select (JsonNode)new JsonArray(a, b, c)]),
            }),
            ("other", null, new JsonObject { ["icicle.Transform"] = new JsonObject() }),
            // Only a root Entity has a body.
            ("handle", "crate", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.Collider"] = new JsonObject() }));
        Assert.Empty(await DrawnAsync(rig, "other"));
        Assert.Empty(await DrawnAsync(rig, "handle"));

        var drawn = await DrawnAsync(rig, "crate");

        var (min, max) = BoxOf(drawn);
        Near(new Vector3(10f - x, -y, -z), min);
        Near(new Vector3(10f + x, y, z), max);
        if (collider.Contains("Hull")) Assert.Equal(12, drawn.Length);

        // Nothing is drawn again while nothing of it changes.
        rig.Calls.Clear();
        await rig.SpawnAsync("more");
        await rig.SettleAsync();
        Assert.Empty(rig.Sent("render.debug_draw"));
    }

    [Fact]
    public async Task ASelectedFigureShowsItsPartsAndAPartAloneShowsHowFarItsJointTurns()
    {
        static JsonObject Part(Vector3 at, float bendMin, float bendMax, float side) => new()
        {
            ["icicle.Transform"] = At(at),
            ["icicle.RagdollPart"] = new JsonObject { ["from"] = new JsonArray(0, 0, 0), ["to"] = new JsonArray(0, -0.4, 0), ["radius"] = 0.05, ["bendMin"] = bendMin, ["bendMax"] = bendMax, ["side"] = side, ["twist"] = 0 },
        };
        await using var rig = await ShowInViewportAsync(
            ("figure", null, new JsonObject { ["icicle.Transform"] = At(new(5f, 0f, 0f)), ["icicle.Ragdoll"] = new JsonObject() }),
            ("thigh", "figure", Part(new(0f, 1f, 0f), 0f, 0f, 0f)),
            ("shin", "thigh", Part(new(0f, -0.4f, 0f), -MathF.PI / 2f, 0f, 0f)));

        var (low, high) = BoxOf(await DrawnAsync(rig, "figure"));
        Assert.Equal(1.05f, high.Y, 2);
        Assert.Equal(0.15f, low.Y, 2);

        var drawn = await DrawnAsync(rig, "shin");
        // The knee turns the shin from straight down to straight back, by the size of the part.
        var slice = drawn.Single(static l => l.Length > 9);
        var knee = new Vector3(5f, 0.6f, 0f);
        Near(knee, slice[0]);
        Near(new Vector3(0f, 0f, 1f), Vector3.Normalize(slice[1] - knee));
        Near(new Vector3(0f, -1f, 0f), Vector3.Normalize(slice[^2] - knee));
        Assert.All(drawn, static l => Assert.All(l, static p => Assert.True(p.Y < 0.7f)));
    }

    [Fact]
    public async Task ASelectedHingeShowsTheAngleItsLimitsLeaveFree()
    {
        await using var rig = await ShowInViewportAsync(
            ("post", null, new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.RigidBody"] = new JsonObject() }),
            ("door", null, new JsonObject { ["icicle.Transform"] = At(new(0.5f, 0f, 0f)), ["icicle.RigidBody"] = new JsonObject() }),
            ("hinge", null, new JsonObject
            {
                ["icicle.PhysicsJoint"] = new JsonObject { ["kind"] = "hinge", ["bodyA"] = "post", ["bodyB"] = "door", ["anchorB"] = new JsonArray(-0.5, 0, 0), ["minLimit"] = 0, ["maxLimit"] = Math.PI / 2 },
            }));

        var slice = (await DrawnAsync(rig, "hinge")).Single(static l => l.Length > 9);

        Near(default, slice[0]);
        Assert.All(slice, static p => Assert.Equal(0f, p.Y, 4));
        Assert.Equal(0f, Vector3.Dot(slice[1], slice[^2]), 4);
    }
}
