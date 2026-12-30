using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>On the camera: which view it goes to.</summary>
[IcicleComponent("cloister.Visitor")]
public partial struct VisitorComponent
{
    [IcicleField(Default = 1u)] public uint View;
}

/// <summary>Turns about an axis, in radians per second.</summary>
[IcicleComponent("cloister.Spin")]
public partial struct SpinComponent
{
    public Vector3 Axis;
    [IcicleField(Default = 1f)] public float Speed;
}

/// <summary>Swings from side to side: how far in radians, and how many seconds there and back.</summary>
[IcicleComponent("cloister.Swing")]
public partial struct SwingComponent
{
    [IcicleField(Default = 0.1f)] public float Angle;
    [IcicleField(Default = 3f, Min = 0.1)] public float Period;
    public float Phase;
}

/// <summary>
/// A cloister at dawn that shows what the renderer can do. Everything it shows is set in <c>Assets/Scenes/Cloister.scene</c>;
/// this file moves the camera from view to view, and gives the Dev Console names for a few things of the game.
/// </summary>
public static class Game
{
    /// <summary>A place to look from. Its Transform is where the camera goes.</summary>
    public static ComponentDefinition View { get; } = ComponentDefinition.Define(
        "cloister.View",
        ComponentSchema.Create(
            ("order", FieldSchema.U32.Default(1u)),
            ("title", FieldSchema.FixedString(128)),
            ("focus", FieldSchema.F32.Default(10f).Unit("m").Bounds(0.1, 1000)),
            ("blur", FieldSchema.F32.Default(0f).Bounds(0, 16))));

    public static ComponentDefinition Sun { get; } = ComponentDefinition.DefineTag("cloister.Sun");

    /// <summary>A number of the game. A System reads it; without a Dev Console it is the default.</summary>
    public static ConsoleVariable RingSpeed { get; } = new(
        "cloister.ringSpeed", FieldSchema.F32.Default(1f).Bounds(0, 20), "How fast the rings of the armillary turn, as a multiple.");

    /// <summary>A name for something kept elsewhere: how steeply the light of the sun falls.</summary>
    public static ConsoleVariable SunHeight { get; } = new(
        "cloister.sunHeight",
        FieldSchema.F32.Default(28f).Bounds(1, 89).Unit("°"),
        "How high the sun stands.",
        read: static world => MathF.Round(Height(TheSun(world).At), 2),
        write: static (world, value) =>
        {
            var (sun, at) = TheSun(world);
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, (Height(at) - (float)value) * MathF.PI / 180f);
            world.Set(sun, Transform, at with { Rotation = Quaternion.Normalize(Turn(at) * turn).AsVector4() });
        });

    /// <summary>Something the game does.</summary>
    public static ConsoleCommand Visit { get; } = new(
        "cloister.visit",
        "Goes to a view.",
        static call => call.World.Query(new QuerySpec([QueryTerm.Write(Visitor)])).ForEach((_, row) => row.Set(Visitor, new VisitorComponent { View = (uint)call.Arguments[0] })),
        ("view", FieldSchema.U32.Bounds(1, 6)));

    private static ComponentDefinition<VisitorComponent> Visitor => VisitorComponent.Definition;
    private static ComponentDefinition<SpinComponent> Spin => SpinComponent.Definition;
    private static ComponentDefinition<SwingComponent> Swing => SwingComponent.Definition;
    private static ComponentDefinition<TransformData> Transform => CoreComponents.Transform;

    private static readonly SystemDefinition VisitSystem = SystemDefinition.Define(
        "cloister.visit",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(InputPlugin.InputState),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["screen"] = SystemParam.Screen(),
            ["views"] = SystemParam.Query([QueryTerm.Read(View), QueryTerm.Read(Transform)]),
            ["visitors"] = SystemParam.Query([QueryTerm.Write(Visitor), QueryTerm.Write(Transform)]),
            ["lens"] = SystemParam.Query([QueryTerm.Write(LightingComponents.PostProcess)], new QueryFilter(Without: [VolumeComponents.Volume])),
            ["plain"] = SystemParam.Query([QueryTerm.Write(VolumeComponents.Volume)], new QueryFilter(With: [LightingComponents.PostProcess])),
        },
        run: static ctx =>
        {
            var input = ctx.Resource<InputStateStore>("input");
            var views = ctx.Query("views");
            var count = 0u;
            views.ForEach((_, _) => count++);
            var near = 1f - MathF.Exp(-2.5f * ctx.Resource<TimeData>("time").Dt);
            ctx.Query("visitors").ForEach((_, visitor) =>
            {
                var view = visitor.Get(Visitor).View;
                if (input.JustPressed("next")) view = view % count + 1;
                if (input.JustPressed("back")) view = (view + count - 2) % count + 1;
                for (var i = 1u; i <= count; i++)
                {
                    if (input.JustPressed($"view{i}")) view = i;
                }
                visitor.Set(Visitor, new VisitorComponent { View = view });
                views.ForEach((_, row) =>
                {
                    if (row.GetField<uint>(View, "order") != view) return;
                    var (at, to) = (visitor.Get(Transform), row.Get(Transform));
                    visitor.Set(Transform, at with
                    {
                        Translation = Vector3.Lerp(at.Translation, to.Translation, near),
                        Rotation = Quaternion.Slerp(Turn(at), Turn(to), near).AsVector4(),
                    });
                    ctx.Query("lens").ForEach((_, lens) =>
                    {
                        foreach (var (field, from) in new[] { ("dofFocusDistance", "focus"), ("dofBlurScale", "blur") })
                        {
                            lens.SetField(LightingComponents.PostProcess, field, float.Lerp(lens.GetField<float>(LightingComponents.PostProcess, field), row.GetField<float>(View, from), near));
                        }
                    });
                    ctx.Screen.Print($"{view}/{count}  {row.GetField<string>(View, "title")}", Line("cloister.view", new ScreenColor(1f, 0.86f, 0.62f)));
                });
            });

            // A Volume around everything holds the picture without any effect; its weight decides which of the two is seen.
            var plain = false;
            ctx.Query("plain").ForEach((_, row) =>
            {
                plain = row.GetField<float>(VolumeComponents.Volume, "weight") > 0f != input.JustPressed("plain");
                row.SetField(VolumeComponents.Volume, "weight", plain ? 1f : 0f);
            });
            ctx.Screen.Print(plain ? "All effects are off. Space: on" : "Space: all effects off", Line("cloister.plain"));
            ctx.Screen.Print("Left, Right or 1 to 6: another view", Line("cloister.keys"));
            ctx.Screen.Print("` opens the command line: render.ssrEnabled off, cloister.sunHeight 12", Line("cloister.console"));
        });

    private static readonly SystemDefinition MoveSystem = SystemDefinition.Define(
        "cloister.move",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["console"] = SystemParam.Res(ConsoleValues.Resource),
            ["spinning"] = SystemParam.Query([QueryTerm.Read(Spin), QueryTerm.Write(Transform)]),
            ["swinging"] = SystemParam.Query([QueryTerm.Read(Swing), QueryTerm.Write(Transform)]),
        },
        run: static ctx =>
        {
            var time = ctx.Resource<TimeData>("time");
            var turn = time.Dt * ctx.Resource<ConsoleValues>("console").Get<float>(RingSpeed);
            ctx.Query("spinning").ForEach((_, row) =>
            {
                var (spin, at) = (row.Get(Spin), row.Get(Transform));
                row.Set(Transform, at with { Rotation = Quaternion.Normalize(Turn(at) * Quaternion.CreateFromAxisAngle(spin.Axis, spin.Speed * turn)).AsVector4() });
            });
            ctx.Query("swinging").ForEach((_, row) =>
            {
                var swing = row.Get(Swing);
                var angle = swing.Angle * MathF.Sin(time.Elapsed * MathF.Tau / swing.Period + swing.Phase);
                row.Set(Transform, row.Get(Transform) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angle).AsVector4() });
            });
        });

    private static ScreenPrintOptions Line(string key, ScreenColor? color = null) =>
        new() { Key = key, Duration = Optional<double?>.Some(0.0), Color = color };

    private static Quaternion Turn(in TransformData at) => at.Rotation.AsQuaternion();

    private static (Entity Entity, TransformData At) TheSun(World world)
    {
        (Entity, TransformData) sun = default;
        world.Query(new QuerySpec([QueryTerm.Read(Transform)], new QueryFilter(With: [Sun]))).ForEach((entity, row) => sun = (entity, row.Get(Transform)));
        return sun;
    }

    /// <summary>Degrees above the horizon. The light travels along -Z of its Entity.</summary>
    private static float Height(in TransformData sun) => MathF.Asin(Vector3.Transform(Vector3.UnitZ, Turn(sun)).Y) * 180f / MathF.PI;

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "cloister",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 1280, ["height"] = 720 }),
            RenderPlugins.Default, InputPlugin.Instance,
        ],
        register: [View, Sun, Visitor, Spin, Swing, RingSpeed, SunHeight, Visit, VisitSystem, MoveSystem],
        startSync: static (ctx, _) =>
        {
            var actions = ctx.World.GetObjectResource<InputActionsStore>(InputPlugin.InputActions)!;
            actions.Bind("next", [new KeyBinding("ArrowRight"), new GamepadButtonBinding(GamepadButton.RightBumper)]);
            actions.Bind("back", [new KeyBinding("ArrowLeft"), new GamepadButtonBinding(GamepadButton.LeftBumper)]);
            actions.Bind("plain", [new KeyBinding("Space"), new GamepadButtonBinding(GamepadButton.A)]);
            for (var i = 1; i <= 6; i++) actions.Bind($"view{i}", [new KeyBinding($"Digit{i}")]);
        });
}
