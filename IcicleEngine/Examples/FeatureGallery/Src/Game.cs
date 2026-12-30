using System;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics.Jolt;
using Icicle.Render.Extract;
using Icicle.Render.Gi;
using Icicle.UI;

/// <summary>Turns its Entity about the world Y axis, in radians per second.</summary>
[IcicleComponent("gallery.Spin")]
public partial struct SpinComponent
{
    public float Speed;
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
    ];

    /// <summary>What the Scene of a hall shows, and its place among <see cref="Halls"/>, from 1.</summary>
    public static ComponentDefinition Hall { get; } = ComponentDefinition.Define(
        "gallery.Hall", ComponentSchema.Create(("order", FieldSchema.U32.Default(1u)), ("title", FieldSchema.FixedString(128))));

    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "gallery.spin",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["spinning"] = SystemParam.Query([QueryTerm.Read(SpinComponent.Definition), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var dt = ctx.Resource<TimeData>("time").Dt;
            ctx.Query("spinning").ForEach((_, row) =>
            {
                var at = row.Get(CoreComponents.Transform);
                var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, row.Get(SpinComponent.Definition).Speed * dt);
                row.Set(CoreComponents.Transform, at with { Rotation = Quaternion.Normalize(turn * at.Rotation.AsQuaternion()).AsVector4() });
            });
        });

    /// <summary>Left, Right or a digit asks for another hall; it takes over once its assets are there.</summary>
    private static SystemDefinition VisitSystem(Action entered)
    {
        uint next = 0;
        return SystemDefinition.Define(
            "gallery.visit",
            on: CoreSchedules.Update,
            paramsMap: new()
            {
                ["world"] = SystemParam.World(),
                ["input"] = SystemParam.Res(InputPlugin.InputState),
                ["halls"] = SystemParam.Query([QueryTerm.Read(Hall)]),
                ["screen"] = SystemParam.Screen(),
            },
            run: ctx =>
            {
                var (world, input) = (ctx.World, ctx.Resource<InputStateStore>("input"));
                var (at, count) = (0, Halls.Length);
                ctx.Query("halls").ForEach((_, row) =>
                {
                    at = (int)row.GetField<uint>(Hall, "order") - 1;
                    ctx.Screen.Print($"{at + 1}/{count}  {row.GetField<string>(Hall, "title")}", Line("gallery.hall", new ScreenColor(1f, 0.86f, 0.62f)));
                });
                ctx.Screen.Print($"Left, Right or 1 to {count}: another hall", Line("gallery.keys"));

                var to = at;
                if (input.JustPressed("next")) to = (at + 1) % count;
                if (input.JustPressed("back")) to = (at + count - 1) % count;
                for (var i = 0; i < count; i++)
                {
                    if (input.JustPressed($"hall{i + 1}")) to = i;
                }
                var assets = world.GetObjectResource<AssetStore>(CoreResources.Assets)!;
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

    internal static ScreenPrintOptions Line(string key, ScreenColor? color = null) =>
        new() { Key = key, Duration = Optional<double?>.Some(0.0), Color = color };

    /// <summary>The rotation of something at <paramref name="from"/> that looks at <paramref name="to"/>.</summary>
    internal static Vector4 Look(Vector3 from, Vector3 to)
    {
        Matrix4x4.Invert(Matrix4x4.CreateLookAt(from, to, Vector3.UnitY), out var turn);
        return Quaternion.CreateFromRotationMatrix(turn).AsVector4();
    }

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
            requires:
            [
                PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 1280, ["height"] = 720 }),
                RenderPlugins.Default, ToonPlugin.Plugin, UiPlugin.Plugin, InputPlugin.Instance,
                PluginRef.From(JoltPhysicsPlugin.Instance, new JsonObject { ["interpolate"] = false, ["workerThreads"] = 0 }),
            ],
            register:
            [
                Hall, SpinComponent.Definition, SpinSystem, VisitSystem(BakeProbes),
                .. GlobalIllumination.Entries, .. VirtualGeometry.Entries, .. Particles.Entries, .. Reflections.Entries,
                .. CharacterAnimation.Entries, .. WorldStreaming.Entries, .. WorldUi.Entries,
            ],
            startSync: (ctx, _) =>
            {
                context = ctx;
                BakeProbes();
                var actions = ctx.World.GetObjectResource<InputActionsStore>(InputPlugin.InputActions)!;
                actions.Bind("next", [new KeyBinding("ArrowRight"), new GamepadButtonBinding(GamepadButton.RightBumper)]);
                actions.Bind("back", [new KeyBinding("ArrowLeft"), new GamepadButtonBinding(GamepadButton.LeftBumper)]);
                for (var i = 1; i <= Halls.Length; i++) actions.Bind($"hall{i}", [new KeyBinding($"Digit{i}")]);
            },
            disposeSync: (_, _) => bake?.Dispose());
    }
}
