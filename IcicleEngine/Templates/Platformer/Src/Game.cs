using System;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render.Extract;

/// <summary>The Tile Map that is drawn and stood on. Paint it in the Inspector.</summary>
[IcicleComponent("game.Level")]
public partial struct LevelComponent
{
    [IcicleField(AssetKind = "icicle.tileMap")] public AssetHandle Map;
}

[IcicleComponent("game.Player")]
public partial struct PlayerComponent
{
    /// <summary>Tiles per second.</summary>
    [IcicleField(Default = 7f)] public float Speed;

    /// <summary>Tiles per second upward.</summary>
    [IcicleField(Default = 13f)] public float Jump;

    /// <summary>Where the player is again after a fall.</summary>
    public Vector3 Start;

    /// <summary>The way since the player last stood still, in tiles.</summary>
    public float Way;
}

public static class Game
{
    /// <summary>The pictures side by side in <c>Assets/Sprites/figure.png</c>: standing, four of a run, a jump.</summary>
    private const int Pictures = 6;

    /// <summary>The Sprite that shows the player.</summary>
    public static ComponentDefinition Figure { get; } = ComponentDefinition.DefineTag("game.Figure");

    private static ComponentDefinition<LevelComponent> Level => LevelComponent.Definition;
    private static ComponentDefinition<PlayerComponent> Player => PlayerComponent.Definition;

    /// <summary>Gives the tiles Sprites and Colliders, and again whatever was painted since.</summary>
    private static SystemDefinition LevelSystem()
    {
        TileSprites? sprites = null;
        TileColliders? colliders = null;
        return SystemDefinition.Define(
            "game.level",
            on: CoreSchedules.First,
            paramsMap: new()
            {
                ["world"] = SystemParam.World(),
                ["assets"] = SystemParam.Res(CoreResources.Assets),
                ["levels"] = SystemParam.Query([QueryTerm.Read(Level)]),
            },
            run: ctx =>
            {
                var (world, assets) = (ctx.World, ctx.Resource<AssetStore>("assets"));
                (TileMap Map, TileSet Set)? level = null;
                ctx.Query("levels").ForEach((_, row) =>
                {
                    if (assets.GetData<TileMap>(row.Get(Level).Map) is { } map && assets.GetData<TileSet>(map.TileSetHandle) is { } set) level = (map, set);
                });
                if (level is not var (tiles, look)) return;
                var all = new TileArea(0, 0, tiles.Width, tiles.Height);
                (sprites ??= new TileSprites(world)).Sync(tiles, look, all, look.TextureHandle);
                (colliders ??= new TileColliders(world)).Sync(tiles, look, all);
            });
    }

    private static readonly SystemDefinition WalkSystem = SystemDefinition.Define(
        "game.walk",
        on: CoreSchedules.FixedUpdate,
        before: [PhysicsPlugin.PhysicsSetId],
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(InputPlugin.InputState),
            ["players"] = SystemParam.Query([QueryTerm.Read(Player), QueryTerm.Read(PhysicsComponents.CharacterState2D), QueryTerm.Write(PhysicsComponents.CharacterMove2D), QueryTerm.Write(CoreComponents.Transform)]),
        },
        run: static ctx =>
        {
            var input = ctx.Resource<InputStateStore>("input");
            ctx.Query("players").ForEach((_, row) =>
            {
                var (player, at) = (row.Get(Player), row.Get(CoreComponents.Transform));
                var jump = input.JustPressed("jump") && OnGround(row);
                var flags = jump ? CharacterMoveFlags.Jump : CharacterMoveFlags.None;
                if (at.Translation.Y < -4f)
                {
                    row.Set(CoreComponents.Transform, at with { Translation = player.Start });
                    flags = CharacterMoveFlags.Teleport;
                }
                row.SetField(PhysicsComponents.CharacterMove2D, "velocity", new[] { (float)input.ActionValue("walk") * player.Speed, jump ? player.Jump : 0f });
                row.SetField(PhysicsComponents.CharacterMove2D, "flags", (uint)flags);
            });
        });

    private static readonly SystemDefinition ShowSystem = SystemDefinition.Define(
        "game.show",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["players"] = SystemParam.Query([QueryTerm.Write(Player), QueryTerm.Read(PhysicsComponents.CharacterState2D), QueryTerm.Read(CoreComponents.Transform)]),
            ["figures"] = SystemParam.Query([QueryTerm.Write(SpriteComponents.Sprite), QueryTerm.Write(CoreComponents.Transform)], new QueryFilter(With: [Figure])),
            ["cameras"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform)], new QueryFilter(With: [CameraComponents.Camera])),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var time = ctx.Resource<TimeData>("time");
            ctx.Query("players").ForEach((_, row) =>
            {
                var (player, on) = (row.Get(Player), row.Get(CoreComponents.Transform).Translation);
                var speed = row.GetField<float[]>(PhysicsComponents.CharacterState2D, "velocity")[0];
                player.Way = MathF.Abs(speed) < 0.1f ? 0f : player.Way + MathF.Abs(speed) * time.Dt;
                row.Set(Player, player);

                var picture = !OnGround(row) ? Pictures - 1 : player.Way == 0f ? 0 : 1 + (int)(player.Way / 0.6f) % 4;
                ctx.Query("figures").ForEach((_, figure) =>
                {
                    figure.SetField(SpriteComponents.Sprite, "rect", new[] { picture / (float)Pictures, 0f, 1f / Pictures, 1f });
                    if (MathF.Abs(speed) > 0.1f) figure.Set(CoreComponents.Transform, figure.Get(CoreComponents.Transform) with { Scale = new Vector3(MathF.Sign(speed), 1f, 1f) });
                });

                // The camera stays inside the level: 56 by 16 tiles, of which it shows 12 from top to bottom.
                ctx.Query("cameras").ForEach((_, camera) =>
                {
                    var now = camera.Get(CoreComponents.Transform);
                    var to = new Vector3(Math.Clamp(on.X, 11f, 45f), Math.Clamp(on.Y + 1f, 6f, 10f), now.Translation.Z);
                    camera.Set(CoreComponents.Transform, now with { Translation = Vector3.Lerp(now.Translation, to, 1f - MathF.Exp(-8f * time.Dt)) });
                });
            });
            if (time.Frame == 0)
                ctx.Screen.Print("A, D or arrows: walk | Space: jump", new ScreenPrintOptions { Key = "game.keys", Duration = Optional<double?>.Some(8.0) });
        });

    private static bool OnGround(in RowCursor row) => row.GetField<string>(PhysicsComponents.CharacterState2D, "groundState") == "onGround";

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "game",
        requires:
        [
            RenderPlugin.Plugin, RenderPlugins.Default, InputPlugin.Instance,
            PluginRef.From(JoltPhysicsPlugin.Instance, new JsonObject { ["workerThreads"] = 0 }),
        ],
        register: [Level, Player, Figure, LevelSystem(), WalkSystem, ShowSystem],
        startSync: static (ctx, _) =>
        {
            var actions = ctx.World.GetObjectResource<InputActionsStore>(InputPlugin.InputActions)!;
            actions.Bind("walk", [new KeyBinding("KeyD"), new KeyBinding("ArrowRight"), new KeyBinding("KeyA", -1), new KeyBinding("ArrowLeft", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
            actions.Bind("jump", [new KeyBinding("Space"), new KeyBinding("KeyW"), new KeyBinding("ArrowUp"), new GamepadButtonBinding(GamepadButton.A)]);
        });
}
