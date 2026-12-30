using System;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render.Extract;

/// <summary>Walks and jumps where its camera looks; the figure below it turns that way and moves its limbs.</summary>
[IcicleComponent("game.Player")]
public partial struct PlayerComponent
{
    /// <summary>Meters per second.</summary>
    [IcicleField(Default = 4.5f)] public float Speed;

    /// <summary>Meters per second upward.</summary>
    [IcicleField(Default = 5f)] public float Jump;

    /// <summary>Radians per pixel of the mouse.</summary>
    [IcicleField(Default = 0.003f)] public float Look;
    public Entity Figure;
    public Entity Camera;
    public float Yaw;
    public float Pitch;
    public bool Looking;

    /// <summary>How fast it goes now, smoothed: what the limbs follow.</summary>
    public float Stride;
}

public static class Game
{
    /// <summary>Radians per second of a stick pushed all the way.</summary>
    private const float StickSpeed = 2.6f;

    // The places of the parameters in Assets/Animations/Figure.animgraph.
    private const int SpeedParam = 0;
    private const int InAirParam = 1;

    private static ComponentDefinition<PlayerComponent> Player => PlayerComponent.Definition;

    private static SystemDefinition LookSystem(FollowCamera follow) => SystemDefinition.Define(
        "game.look",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(InputPlugin.InputState),
            ["frame"] = SystemParam.Res(HostInputPlugin.InputFrame),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["players"] = SystemParam.Query([QueryTerm.Write(Player)]),
            ["screen"] = SystemParam.Screen(),
        },
        run: ctx =>
        {
            var (input, time) = (ctx.Resource<InputStateStore>("input"), ctx.Resource<TimeData>("time"));
            var (stickX, stickY) = input.Axis2d("look");
            ctx.Query("players").ForEach((entity, row) =>
            {
                var before = row.Get(Player);
                var player = before;
                // The mouse turns the view from the first click on, until Escape.
                if (input.IsMouseJustPressed(0)) player.Looking = true;
                if (input.IsKeyJustPressed("Escape")) player.Looking = false;
                if (player.Looking != before.Looking) ctx.Resource<InputFrameStore>("frame").HostInput?.SetPointerLock("main", player.Looking);
                var (dx, dy) = before.Looking ? input.MouseDelta : default;
                player.Yaw -= (float)dx * player.Look + (float)stickX * StickSpeed * time.Dt;
                player.Pitch = Math.Clamp(player.Pitch - (float)dy * player.Look - (float)stickY * StickSpeed * time.Dt, -1.2f, 0.6f);
                row.Set(Player, player);
                follow.Follow(player.Camera, entity, new CameraOrbit(Distance: 4.2f, player.Yaw, -player.Pitch, Pivot: new Vector3(0f, 0.7f, 0f), HalfLife: 0.04f));
            });
            if (time.Frame == 0)
                ctx.Screen.Print("WASD: walk | Space: jump | Click: turn the camera | Esc: free the mouse", new ScreenPrintOptions { Key = "game.keys", Duration = Optional<double?>.Some(8.0) });
        });

    private static readonly SystemDefinition WalkSystem = SystemDefinition.Define(
        "game.walk",
        on: CoreSchedules.FixedUpdate,
        before: [PhysicsPlugin.PhysicsSetId],
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(InputPlugin.InputState),
            ["players"] = SystemParam.Query([QueryTerm.Read(Player), QueryTerm.Read(PhysicsComponents.CharacterState), QueryTerm.Write(PhysicsComponents.CharacterMove)]),
        },
        run: static ctx =>
        {
            var input = ctx.Resource<InputStateStore>("input");
            var (x, z) = input.Axis2d("walk");
            ctx.Query("players").ForEach((_, row) =>
            {
                var player = row.Get(Player);
                var jump = input.JustPressed("jump") && OnGround(row);
                var velocity = Vector3.Transform(new Vector3((float)x, 0f, (float)z) * player.Speed, Quaternion.CreateFromAxisAngle(Vector3.UnitY, player.Yaw));
                row.SetField(PhysicsComponents.CharacterMove, "velocity", new[] { velocity.X, jump ? player.Jump : 0f, velocity.Z });
                row.SetField(PhysicsComponents.CharacterMove, "flags", (uint)(jump ? CharacterMoveFlags.Jump : CharacterMoveFlags.None));
            });
        });

    private static readonly SystemDefinition AnimateSystem = SystemDefinition.Define(
        "game.animate",
        on: CoreSchedules.Update,
        after: ["game.look"],
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["players"] = SystemParam.Query([QueryTerm.Write(Player), QueryTerm.Read(PhysicsComponents.CharacterState)]),
        },
        run: static ctx =>
        {
            var (world, dt) = (ctx.World, ctx.Resource<TimeData>("time").Dt);
            ctx.Query("players").ForEach((_, row) =>
            {
                var player = row.Get(Player);
                var velocity = new Vector3(row.GetField<float[]>(PhysicsComponents.CharacterState, "velocity")) with { Y = 0f };
                var soon = 1f - MathF.Exp(-12f * dt);
                player.Stride = float.Lerp(player.Stride, velocity.Length(), soon);
                row.Set(Player, player);
                if (!world.TryGet(player.Figure, CoreComponents.Transform, out var at) ||
                    !world.TryGet(player.Figure, AnimationComponents.AnimationController, out var graph)) return;
                if (velocity.Length() > 0.1f)
                {
                    var ahead = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-velocity.X, -velocity.Z));
                    world.Set(player.Figure, CoreComponents.Transform, at with { Rotation = Quaternion.Slerp(at.Rotation.AsQuaternion(), ahead, soon).AsVector4() });
                }
                world.Set(player.Figure, AnimationComponents.AnimationController, graph.WithParam(SpeedParam, player.Stride).WithParam(InAirParam, OnGround(row) ? 0f : 1f));
            });
        });

    private static bool OnGround(in RowCursor row) => row.GetField<string>(PhysicsComponents.CharacterState, "groundState") == "onGround";

    public static IPlugin CreatePlugin()
    {
        var follow = new FollowCamera();
        return new PluginDefinition(
            "game",
            requires:
            [
                RenderPlugin.Plugin, RenderPlugins.Default, InputPlugin.Instance,
                PluginRef.From(JoltPhysicsPlugin.Instance, new JsonObject { ["workerThreads"] = 0 }),
            ],
            register: [Player, LookSystem(follow), WalkSystem, AnimateSystem, follow.System("game.camera")],
            startSync: static (ctx, _) =>
            {
                var actions = ctx.World.GetObjectResource<InputActionsStore>(InputPlugin.InputActions)!;
                actions.Bind("walk.x", [new KeyBinding("KeyD"), new KeyBinding("ArrowRight"), new KeyBinding("KeyA", -1), new KeyBinding("ArrowLeft", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
                actions.Bind("walk.z", [new KeyBinding("KeyS"), new KeyBinding("ArrowDown"), new KeyBinding("KeyW", -1), new KeyBinding("ArrowUp", -1), new GamepadAxisBinding(GamepadAxis.LeftY)]);
                actions.BindAxis2d("walk", new Axis2dBinding("walk.x", "walk.z"));
                actions.Bind("look.x", [new GamepadAxisBinding(GamepadAxis.RightX)]);
                actions.Bind("look.y", [new GamepadAxisBinding(GamepadAxis.RightY)]);
                actions.BindAxis2d("look", new Axis2dBinding("look.x", "look.y"));
                actions.Bind("jump", [new KeyBinding("Space"), new GamepadButtonBinding(GamepadButton.A)]);
            });
    }
}
