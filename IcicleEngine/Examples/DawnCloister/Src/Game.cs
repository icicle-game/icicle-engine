using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Render;

/// <summary>A place to look from. Its Transform is where the camera goes.</summary>
[IcicleComponent("cloister.View")]
public partial struct View
{
    public uint Order = 1;
    public FixedString128 Title;
    [IcicleField(Min = 0.1, Max = 1000, Unit = "m")] public float Focus = 10f;
    [IcicleField(Min = 0, Max = 16)] public float Blur;
}

/// <summary>On the camera: which view it goes to.</summary>
[IcicleComponent("cloister.Visitor")]
public partial struct Visitor
{
    public uint View = 1;
}

/// <summary>Turns about an axis, in radians per second.</summary>
[IcicleComponent("cloister.Spin")]
public partial struct Spin
{
    public Vector3 Axis;
    public float Speed = 1f;
}

/// <summary>Swings from side to side: how far in radians, and how many seconds there and back.</summary>
[IcicleComponent("cloister.Swing")]
public partial struct Swing
{
    public float Angle = 0.1f;
    [IcicleField(Min = 0.1)] public float Period = 3f;
    public float Phase;
}

[IcicleComponent("cloister.Sun")]
public partial struct Sun;

/// <summary>
/// A cloister at dawn that shows what the renderer can do. Everything it shows is set in <c>Assets/Scenes/Cloister.scene</c>;
/// this file moves the camera from view to view, and gives the Dev Console names for a few things of the game.
/// </summary>
public static class Game
{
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
            world.Set(sun, at with { Rotation = Quaternion.Normalize(at.Rotation * turn) });
        });

    /// <summary>Something the game does.</summary>
    public static ConsoleCommand Visit { get; } = new(
        "cloister.visit",
        "Goes to a view.",
        static call =>
        {
            foreach (Mut<Visitor> visitor in Query<Mut<Visitor>>.In(call.World)) visitor.Value = new Visitor { View = (uint)call.Arguments[0] };
        },
        ("view", FieldSchema.U32.Bounds(1, 6)));

    private static readonly SystemDefinition VisitSystem = SystemDefinition.Define(
        "cloister.visit",
        on: CoreSchedules.Update,
        run: static (InputStateStore input, TimeData time, ScreenPrinter screen, Query<View, Transform> views, Query<Mut<Visitor>, Mut<Transform>> visitors,
            Query<Mut<PostProcess>, Without<Volume>> lenses, Query<Mut<Volume>, With<PostProcess>> volumes) =>
        {
            var count = 0u;
            foreach (var _ in views) count++;
            var near = 1f - MathF.Exp(-2.5f * time.Dt);
            foreach (var (visitor, at) in visitors)
            {
                var number = visitor.Value.View;
                if (input.JustPressed("next")) number = number % count + 1;
                if (input.JustPressed("back")) number = (number + count - 2) % count + 1;
                for (var i = 1u; i <= count; i++)
                {
                    if (input.JustPressed($"view{i}")) number = i;
                }
                visitor.Value = new Visitor { View = number };
                foreach (var (view, to) in views)
                {
                    if (view.Order != number) continue;
                    at.Value = at.Value with
                    {
                        Translation = Vector3.Lerp(at.Value.Translation, to.Translation, near),
                        Rotation = Quaternion.Slerp(at.Value.Rotation, to.Rotation, near),
                    };
                    foreach (var (lens, _) in lenses)
                    {
                        lens.Value = lens.Value with
                        {
                            DofFocusDistance = float.Lerp(lens.Value.DofFocusDistance, view.Focus, near),
                            DofBlurScale = float.Lerp(lens.Value.DofBlurScale, view.Blur, near),
                        };
                    }
                    screen.Print($"{number}/{count}  {view.Title}", key: "cloister.view", seconds: 0, color: new ScreenColor(1f, 0.86f, 0.62f));
                }
            }

            // A Volume around everything holds the picture without any effect; its weight decides which of the two is seen.
            var plain = false;
            foreach (var (volume, _) in volumes)
            {
                plain = volume.Value.Weight > 0f != input.JustPressed("plain");
                volume.Value = volume.Value with { Weight = plain ? 1f : 0f };
            }
            screen.Print(plain ? "All effects are off. Space: on" : "Space: all effects off", key: "cloister.plain", seconds: 0);
            screen.Print("Left, Right or 1 to 6: another view", key: "cloister.keys", seconds: 0);
            screen.Print("` opens the command line: render.ssrEnabled off, cloister.sunHeight 12", key: "cloister.console", seconds: 0);
        });

    private static readonly SystemDefinition MoveSystem = SystemDefinition.Define(
        "cloister.move",
        on: CoreSchedules.Update,
        run: static (TimeData time, ConsoleValues console, Query<Spin, Mut<Transform>> spinning, Query<Swing, Mut<Transform>> swinging) =>
        {
            var turn = time.Dt * console.Get<float>(RingSpeed);
            foreach (var (spin, at) in spinning)
                at.Value = at.Value with { Rotation = Quaternion.Normalize(at.Value.Rotation * Quaternion.CreateFromAxisAngle(spin.Axis, spin.Speed * turn)) };
            foreach (var (swing, at) in swinging)
            {
                var angle = swing.Angle * MathF.Sin(time.Elapsed * MathF.Tau / swing.Period + swing.Phase);
                at.Value = at.Value with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angle) };
            }
        });

    private static (Entity Entity, Transform At) TheSun(World world)
    {
        foreach (var (entity, at, _) in Query<Transform, With<Sun>>.In(world)) return (entity, at);
        return default;
    }

    /// <summary>Degrees above the horizon. The light travels along -Z of its Entity.</summary>
    private static float Height(in Transform sun) => MathF.Asin(Vector3.Transform(Vector3.UnitZ, sun.Rotation).Y) * 180f / MathF.PI;

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "cloister",
        register: [View.Definition, Sun.Definition, Visitor.Definition, Spin.Definition, Swing.Definition, RingSpeed, SunHeight, Visit, VisitSystem, MoveSystem],
        startSync: static (ctx, _) =>
        {
            var actions = ctx.World.Resource<InputActionsStore>();
            actions.Bind("next", [new KeyBinding("ArrowRight"), new GamepadButtonBinding(GamepadButton.RightBumper)]);
            actions.Bind("back", [new KeyBinding("ArrowLeft"), new GamepadButtonBinding(GamepadButton.LeftBumper)]);
            actions.Bind("plain", [new KeyBinding("Space"), new GamepadButtonBinding(GamepadButton.A)]);
            for (var i = 1; i <= 6; i++) actions.Bind($"view{i}", [new KeyBinding($"Digit{i}")]);
        });
}
