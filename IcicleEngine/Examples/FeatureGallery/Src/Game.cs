using System;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.Gi;

/// <summary>Turns its Entity about the world Y axis, in radians per second.</summary>
[IcicleComponent("gallery.Spin")]
public partial struct Spin
{
    public float Speed;
}

/// <summary>What the Scene of a hall shows, and its place among <see cref="Game.Halls"/>, from 1.</summary>
[IcicleComponent("gallery.Hall")]
public partial struct Hall
{
    public uint Order = 1;
    public FixedString128 Title;
}

/// <summary>
/// One hall for each feature: a Scene in <c>Assets/Halls</c>, its assets in the folder of the same name, and its code in
/// <c>Src/Halls</c>. Every hall also runs on its own, with <c>--scene Assets/Halls/Particles.scene</c>.
/// </summary>
public static class Game
{
    /// <summary>The Scenes of the halls, in order.</summary>
    public static readonly string[] Halls =
    [
        "icicle.scene:h30hrqv6qs", "icicle.scene:jjy7qfqsp1", "icicle.scene:y3wfy40213", "icicle.scene:p8r5q7s3t2",
        "icicle.scene:hac6k7xyb3", "icicle.scene:cr8s1t2v3w", "icicle.scene:ws6s1t2v3w", "icicle.scene:fg7w1v2w3x",
        "icicle.scene:rd1s1t2v3w", "icicle.scene:wa1s1t2v3w", "icicle.scene:md1s1t2v3w",
    ];

    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "gallery.spin",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<Spin, Mut<Transform>> spinning) =>
        {
            foreach (var (spin, at) in spinning)
            {
                var turn = SimMath.AxisAngle(Vector3.UnitY, spin.Speed * time.Dt);
                at.Value = at.Value with { Rotation = Quaternion.Normalize(turn * at.Value.Rotation) };
            }
        });

    /// <summary>Left, Right or a digit asks for another hall; it takes over once its assets are there.</summary>
    private static SystemDefinition VisitSystem(Action entered)
    {
        uint next = 0;
        return SystemDefinition.Define(
            "gallery.visit",
            on: CoreSchedules.Update,
            run: (World world, InputStateStore input, AssetStore assets, ScreenPrinter screen, Query<Hall> halls) =>
            {
                var (at, count) = (0, Halls.Length);
                foreach (Hall hall in halls)
                {
                    at = (int)hall.Order - 1;
                    screen.Print($"{hall.Order}/{count}  {hall.Title}", key: "gallery.hall", seconds: 0, color: new ScreenColor(1f, 0.86f, 0.62f));
                }
                screen.Print("Left, Right or a digit: another hall", key: "gallery.keys", seconds: 0);

                var to = at;
                if (input.JustPressed("next")) to = (at + 1) % count;
                if (input.JustPressed("back")) to = (at + count - 1) % count;
                for (var i = 0; i < Math.Min(count, 10); i++)
                {
                    if (input.JustPressed($"hall{i + 1}")) to = i;
                }
                if (to != at) next = assets.Load(Halls[to]);
                if (next == 0) return;
                if (assets.GetInfo(next)?.State == AssetState.Failed) throw new InvalidOperationException(assets.GetInfo(next)!.Error);
                if (!Ready(assets, next)) return;
                var scene = assets.GetData<JsonObject>(next)!;
                next = 0;
                SceneCodec.LoadScene(world, (JsonObject)scene.DeepClone(), SceneLoadMode.Replace);
                entered();
            });
    }

    private static bool Ready(AssetStore assets, uint scene) =>
        assets.GetInfo(scene)?.State == AssetState.Ready &&
        assets.DependsOn(scene).All(asset => assets.GetInfo(asset)?.State is AssetState.Ready or AssetState.Failed);

    public static IPlugin CreatePlugin()
    {
        IDisposable? bake = null;
        PluginContext? context = null;
        // The probe of the reflections shows its surroundings as soon as they are drawn once.
        void BakeProbes()
        {
            bake?.Dispose();
            bake = ReflectionProbeBaker.AttachStartupBake(context!, faceSize: 64);
        }

        return new PluginDefinition(
            "gallery",
            requires: [ToonPlugin.Plugin],
            register:
            [
                Hall.Definition, Spin.Definition, SpinSystem, VisitSystem(BakeProbes),
                .. GlobalIllumination.Entries, .. VirtualGeometry.Entries, .. Particles.Entries, .. Reflections.Entries,
                .. CharacterAnimation.Entries, .. WorldStreaming.Entries, .. WorldUi.Entries, .. RagdollHall.Entries,
                .. WaterHall.Entries, .. MeadowHall.Entries,
            ],
            startSync: (ctx, _) =>
            {
                context = ctx;
                BakeProbes();
                var actions = ctx.World.Resource<InputActionsStore>();
                actions.Bind("next", [new KeyBinding("ArrowRight"), new GamepadButtonBinding(GamepadButton.RightBumper)]);
                actions.Bind("back", [new KeyBinding("ArrowLeft"), new GamepadButtonBinding(GamepadButton.LeftBumper)]);
                actions.Bind("push", [new KeyBinding("Space"), new GamepadButtonBinding(GamepadButton.A)]);
                actions.Bind("walk.x", [new KeyBinding("KeyD"), new KeyBinding("KeyA", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
                actions.Bind("walk.z", [new KeyBinding("KeyS"), new KeyBinding("KeyW", -1), new GamepadAxisBinding(GamepadAxis.LeftY)]);
                actions.BindAxis2d("walk", new Axis2dBinding("walk.x", "walk.z"));
                // The tenth is on 0, and those after it have none.
                for (var i = 1; i <= Math.Min(Halls.Length, 10); i++) actions.Bind($"hall{i}", [new KeyBinding($"Digit{i % 10}")]);
            },
            disposeSync: (_, _) => bake?.Dispose());
    }
}
