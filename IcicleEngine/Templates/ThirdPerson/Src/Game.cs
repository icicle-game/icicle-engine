using System;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render;

/// <summary>Walks and jumps where its camera looks; the figure below it turns that way and moves its limbs.</summary>
[IcicleComponent("game.Player")]
public partial struct Player
{
    /// <summary>Meters per second.</summary>
    public float Speed = 4.5f;

    /// <summary>Meters per second upward.</summary>
    public float Jump = 5f;

    /// <summary>Radians per pixel of the mouse.</summary>
    public float Look = 0.003f;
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

    private static SystemDefinition LookSystem(FollowCamera follow) => SystemDefinition.Define(
        "game.look",
        on: CoreSchedules.Update,
        run: (InputStateStore input, InputFrameStore frame, TimeData time, ScreenPrinter screen, Query<Mut<Player>> players) =>
        {
            var (stickX, stickY) = input.Axis2d("look");
            foreach (var (entity, row) in players)
            {
                var player = row.Value;
                var looking = player.Looking;
                // The mouse turns the view from the first click on, until Escape.
                if (input.IsMouseJustPressed(0)) player.Looking = true;
                if (input.IsKeyJustPressed("Escape")) player.Looking = false;
                if (player.Looking != looking) frame.HostInput?.SetPointerLock("main", player.Looking);
                var (dx, dy) = looking ? input.MouseDelta : default;
                player.Yaw -= (float)dx * player.Look + (float)stickX * StickSpeed * time.Dt;
                player.Pitch = Math.Clamp(player.Pitch - (float)dy * player.Look - (float)stickY * StickSpeed * time.Dt, -1.2f, 0.6f);
                row.Value = player;
                follow.Follow(player.Camera, entity, new CameraOrbit(Distance: 4.2f, player.Yaw, -player.Pitch, Pivot: new Vector3(0f, 0.7f, 0f), HalfLife: 0.04f));
            }
            if (time.Frame == 0)
                screen.Print("WASD: walk | Space: jump | Click: turn the camera | Esc: free the mouse", new ScreenPrintOptions { Key = "game.keys", Duration = Optional<double?>.Some(8.0) });
        });

    private static readonly SystemDefinition WalkSystem = SystemDefinition.Define(
        "game.walk",
        on: CoreSchedules.FixedUpdate,
        before: [PhysicsPlugin.PhysicsSetId],
        run: static (InputStateStore input, Query<Player, CharacterState, Mut<CharacterMove>> players) =>
        {
            var (x, z) = input.Axis2d("walk");
            foreach (var (player, state, move) in players)
            {
                var jump = input.JustPressed("jump") && state.GroundState == CharacterGroundState.OnGround;
                var velocity = Vector3.Transform(new Vector3((float)x, 0f, (float)z) * player.Speed, Quaternion.CreateFromAxisAngle(Vector3.UnitY, player.Yaw));
                move.Value = new CharacterMove
                {
                    Velocity = velocity with { Y = jump ? player.Jump : 0f },
                    Flags = jump ? CharacterMoveFlags.Jump : CharacterMoveFlags.None,
                };
            }
        });

    private static readonly SystemDefinition AnimateSystem = SystemDefinition.Define(
        "game.animate",
        on: CoreSchedules.Update,
        after: ["game.look"],
        run: static (TimeData time, Query<Mut<Player>, CharacterState> players, Query<Mut<Transform>, Mut<AnimationController>> figures) =>
        {
            foreach (var (row, state) in players)
            {
                var player = row.Value;
                var velocity = state.Velocity with { Y = 0f };
                var soon = 1f - MathF.Exp(-12f * time.Dt);
                player.Stride = float.Lerp(player.Stride, velocity.Length(), soon);
                row.Value = player;
                if (!figures.TryGet(player.Figure, out var figure)) continue;
                var (at, graph) = figure;
                if (velocity.Length() > 0.1f)
                {
                    var ahead = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-velocity.X, -velocity.Z));
                    at.Value = at.Value with { Rotation = Quaternion.Slerp(at.Value.Rotation, ahead, soon) };
                }
                var inAir = state.GroundState != CharacterGroundState.OnGround;
                graph.Value = graph.Value.WithParam(SpeedParam, player.Stride).WithParam(InAirParam, inAir ? 1f : 0f);
            }
        });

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
            register: [Player.Definition, LookSystem(follow), WalkSystem, AnimateSystem, follow.System("game.camera")],
            startSync: static (ctx, _) =>
            {
                var actions = ctx.World.Resource<InputActionsStore>();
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
