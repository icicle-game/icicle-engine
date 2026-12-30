using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Render;

/// <summary>The Tile Map that is drawn and stood on. Paint it in the Inspector.</summary>
[IcicleComponent("game.Level")]
public partial struct Level
{
    [IcicleField(AssetKind = "icicle.tileMap")] public AssetHandle Map;
}

[IcicleComponent("game.Player")]
public partial struct Player
{
    /// <summary>Tiles per second.</summary>
    public float Speed = 7f;

    /// <summary>Tiles per second upward.</summary>
    public float Jump = 13f;

    /// <summary>Where the player is again after a fall.</summary>
    public Vector3 Start;

    /// <summary>The way since the player last stood still, in tiles.</summary>
    public float Way;
}

/// <summary>The Sprite that shows the player.</summary>
[IcicleComponent("game.Figure")]
public partial struct Figure;

public static class Game
{
    /// <summary>The pictures side by side in <c>Assets/Sprites/figure.png</c>: standing, four of a run, a jump.</summary>
    private const int Pictures = 6;

    /// <summary>Gives the tiles Sprites and Colliders, and again whatever was painted since.</summary>
    private static SystemDefinition LevelSystem()
    {
        TileSprites? sprites = null;
        TileColliders? colliders = null;
        return SystemDefinition.Define(
            "game.level",
            on: CoreSchedules.First,
            run: (World world, AssetStore assets, Query<Level> levels) =>
            {
                (TileMap Map, TileSet Set)? found = null;
                foreach (Level level in levels)
                {
                    if (assets.GetData<TileMap>(level.Map) is { } map && assets.GetData<TileSet>(map.TileSetHandle) is { } set) found = (map, set);
                }
                if (found is not var (tiles, look)) return;
                var all = new TileArea(0, 0, tiles.Width, tiles.Height);
                (sprites ??= new TileSprites(world)).Sync(tiles, look, all, look.TextureHandle);
                (colliders ??= new TileColliders(world)).Sync(tiles, look, all);
            });
    }

    private static readonly SystemDefinition WalkSystem = SystemDefinition.Define(
        "game.walk",
        on: CoreSchedules.FixedUpdate,
        before: [PhysicsPlugin.PhysicsSetId],
        run: static (InputStateStore input, Query<Player, CharacterState2D, Mut<CharacterMove2D>, Mut<Transform>> players) =>
        {
            foreach (var (player, state, move, at) in players)
            {
                var jump = input.JustPressed("jump") && state.GroundState == CharacterGroundState.OnGround;
                var flags = jump ? CharacterMoveFlags.Jump : CharacterMoveFlags.None;
                if (at.Value.Translation.Y < -4f)
                {
                    at.Value = at.Value with { Translation = player.Start };
                    flags = CharacterMoveFlags.Teleport;
                }
                move.Value = new CharacterMove2D
                {
                    Velocity = new Vector2((float)input.ActionValue("walk") * player.Speed, jump ? player.Jump : 0f),
                    Flags = flags,
                };
            }
        });

    private static readonly SystemDefinition ShowSystem = SystemDefinition.Define(
        "game.show",
        on: CoreSchedules.Update,
        run: static (TimeData time, ScreenPrinter screen, Query<Mut<Player>, CharacterState2D, Transform> players,
            Query<Mut<Sprite>, Mut<Transform>, With<Figure>> figures, Query<Mut<Transform>, With<Camera>> cameras) =>
        {
            foreach (var (row, state, on) in players)
            {
                var player = row.Value;
                var speed = state.Velocity.X;
                player.Way = MathF.Abs(speed) < 0.1f ? 0f : player.Way + MathF.Abs(speed) * time.Dt;
                row.Value = player;

                var picture = state.GroundState != CharacterGroundState.OnGround ? Pictures - 1 : player.Way == 0f ? 0 : 1 + (int)(player.Way / 0.6f) % 4;
                foreach (var (sprite, at, _) in figures)
                {
                    sprite.Value = sprite.Value with { Rect = new Vector4(picture / (float)Pictures, 0f, 1f / Pictures, 1f) };
                    if (MathF.Abs(speed) > 0.1f) at.Value = at.Value with { Scale = new Vector3(MathF.Sign(speed), 1f, 1f) };
                }

                // The camera stays inside the level: 56 by 16 tiles, of which it shows 12 from top to bottom.
                foreach (var (camera, _) in cameras)
                {
                    var from = camera.Value.Translation;
                    var to = new Vector3(Math.Clamp(on.Translation.X, 11f, 45f), Math.Clamp(on.Translation.Y + 1f, 6f, 10f), from.Z);
                    camera.Value = camera.Value with { Translation = Vector3.Lerp(from, to, 1f - MathF.Exp(-8f * time.Dt)) };
                }
            }
            if (time.Frame == 0)
                screen.Print("A, D or arrows: walk | Space: jump", key: "game.keys", seconds: 8);
        });

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "game",
        register: [Level.Definition, Player.Definition, Figure.Definition, LevelSystem(), WalkSystem, ShowSystem],
        startSync: static (ctx, _) =>
        {
            var actions = ctx.World.Resource<InputActionsStore>();
            actions.Bind("walk", [new KeyBinding("KeyD"), new KeyBinding("ArrowRight"), new KeyBinding("KeyA", -1), new KeyBinding("ArrowLeft", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
            actions.Bind("jump", [new KeyBinding("Space"), new KeyBinding("KeyW"), new KeyBinding("ArrowUp"), new GamepadButtonBinding(GamepadButton.A)]);
        });
}
