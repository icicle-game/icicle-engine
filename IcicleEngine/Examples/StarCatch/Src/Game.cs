using System;
using System.Numerics;
#region step-5 using
using Icicle.Audio;
#endregion
using Icicle.Core;
#region step-6 using
using Icicle.Text;
using Icicle.UI;
#endregion

/// <summary>Turns its Entity about the Z axis, in radians per second.</summary>
[IcicleComponent("game.Spin")]
public partial struct Spin
{
    public float Speed;
}

#region step-3 component
/// <summary>What the player moves to the left and to the right.</summary>
[IcicleComponent("game.Basket")]
public partial struct Basket
{
    /// <summary>How fast it moves.</summary>
    [IcicleField(Unit = "m/s")]
    public float Speed = 9f;
    #region step-5 field

    /// <summary>Played when a star falls into it.</summary>
    [IcicleField(AssetKind = "icicle.audio")]
    public AssetHandle Sound;
    #endregion
}
#endregion

#region step-4 component
/// <summary>Falls, and starts again above the screen.</summary>
[IcicleComponent("game.Star")]
public partial struct Star
{
    /// <summary>How fast it falls.</summary>
    [IcicleField(Unit = "m/s")]
    public float Speed = 2f;
}
#endregion

#region step-5 resource
/// <summary>How the game stands.</summary>
[IcicleResource("game.Round")]
public partial struct Round
{
    /// <summary>Stars in the basket.</summary>
    public uint Caught;
    #region step-7 fields

    /// <summary>Stars that fell past it.</summary>
    public uint Missed;

    /// <summary>The most stars caught in one round, today or before.</summary>
    public uint Best;
    #endregion
}
#endregion

public static class Game
{
    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "game.spin",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<Spin, Mut<Transform>> spinning) =>
        {
            foreach (var (spin, at) in spinning)
            {
                var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, spin.Speed * time.Dt);
                at.Value = at.Value with { Rotation = Quaternion.Normalize(turn * at.Value.Rotation) };
            }
        });

    #region step-3 system
    /// <summary>How far from the middle the basket goes, and the stars start.</summary>
    private const float Side = 7f;

    private static readonly SystemDefinition MoveSystem = SystemDefinition.Define(
        "game.move",
        on: CoreSchedules.Update,
        run: static (InputStateStore input, TimeData time, Query<Basket, Mut<Transform>> baskets) =>
        {
            foreach (var (basket, at) in baskets)
            {
                var place = at.Value.Translation;
                var way = (float)input.ActionValue("move") * basket.Speed * time.Dt;
                place.X = Math.Clamp(place.X + way, -Side, Side);
                at.Value = at.Value with { Translation = place };
            }
        });
    #endregion

    #region step-4 systems
    private static Vector3 AboveTheScreen(Rng random) => new(random.Range(-Side, Side), 6f, 0f);

    private static readonly SystemDefinition FallSystem = SystemDefinition.Define(
        "game.fall",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<Star, Mut<Transform>> stars) =>
        {
            foreach (var (star, at) in stars)
                at.Value = at.Value with { Translation = at.Value.Translation - Vector3.UnitY * star.Speed * time.Dt };
        });

    private static readonly SystemDefinition AgainSystem = SystemDefinition.Define(
        "game.again",
        on: CoreSchedules.Update,
        after: ["game.fall"],
        run: static (Rng random, Query<Mut<Transform>, With<Star>> stars) =>
        {
            foreach (var (at, _) in stars)
                if (at.Value.Translation.Y < -6f) at.Value = at.Value with { Translation = AboveTheScreen(random) };
        });
    #endregion

    #region step-5 system
    private static readonly SystemDefinition CatchSystem = SystemDefinition.Define(
        "game.catch",
        on: CoreSchedules.Update,
        after: ["game.move", "game.fall"],
        before: ["game.again"],
        run: static (Rng random, ResMut<Round> round, MessageWriter<PlaySound> sounds, Query<Basket, Transform> baskets, Query<Mut<Transform>, With<Star>> stars) =>
        {
            foreach (var (basket, hold) in baskets)
            foreach (var (at, _) in stars)
            {
                if (Vector3.Distance(at.Value.Translation, hold.Translation) > 1f) continue;
                at.Value = at.Value with { Translation = AboveTheScreen(random) };
                round.Value = round.Value with { Caught = round.Value.Caught + 1 };
                sounds.Write(new PlaySound(basket.Sound));
            }
        });
    #endregion

    #region step-6 system
    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "game.hud",
        on: CoreSchedules.PostUpdate,
        run: static (Round round, UiRuntime ui) =>
        {
            var text = $"Stars {round.Caught}";
            #region step-7 text
            text += $"    Missed {round.Missed} of {Lives}    Best {round.Best}";
            if (round.Missed == Lives) text += "    Enter: play again";
            #endregion
            ui.SetWindowUi("main", new UiNode
            {
                Key = "hud",
                Style = new UiStyle { AlignItems = AlignItems.Center, FlexDirection = FlexDirection.Column, Padding = Edges.All(20), Color = new UiColor(0.1, 0.12, 0.2, 1) },
                Children = [new UiNode { Key = "score", Text = new UiText(text, new TextStyle("ui", 26, 34, Weight: 600)) }],
            });
        });
    #endregion

    #region step-7 systems
    private const uint Lives = 3;

    private static readonly SystemDefinition MissSystem = SystemDefinition.Define(
        "game.miss",
        on: CoreSchedules.Update,
        after: ["game.catch"],
        before: ["game.again"],
        run: static (ResMut<Round> round, GameClock clock, HostStorage storage, Query<Transform, With<Star>> stars) =>
        {
            var now = round.Value;
            foreach (var (at, _) in stars)
                if (at.Translation.Y < -6f && now.Missed < Lives) now.Missed++;
            if (now.Missed == Lives && !clock.Paused)
            {
                clock.Paused = true;
                now.Best = Math.Max(now.Best, now.Caught);
                storage.Write("best", $"{now.Best}");
            }
            round.Value = now;
        });

    private static readonly SystemDefinition RestartSystem = SystemDefinition.Define(
        "game.restart",
        // Update stands still while the game is paused, and PostUpdate goes on.
        on: CoreSchedules.PostUpdate,
        run: static (InputStateStore input, GameClock clock, ResMut<Round> round) =>
        {
            if (!clock.Paused || !input.JustPressed("restart")) return;
            clock.Paused = false;
            round.Value = new Round { Best = round.Value.Best };
        });
    #endregion

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "game",
        #region step-3 start
        startSync: static (ctx, _) =>
        {
            var actions = ctx.World.Resource<InputActionsStore>();
            actions.Bind("move", [new KeyBinding("ArrowRight"), new KeyBinding("ArrowLeft", -1), new KeyBinding("KeyD"), new KeyBinding("KeyA", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
            #region step-7 key
            actions.Bind("restart", [new KeyBinding("Enter"), new GamepadButtonBinding(GamepadButton.A)]);
            #endregion
        },
        #endregion
        #region step-7 load
        start: static async (ctx, _, cancel) =>
        {
            var saved = await ctx.World.Resource<HostStorage>().GetAsync("best", cancel);
            if (uint.TryParse(saved, out var best)) ctx.World.SetResource(new Round { Best = best });
        },
        #endregion
        register:
        [
            Spin.Definition, SpinSystem,
            #region step-3 register
            Basket.Definition, MoveSystem,
            #endregion
            #region step-4 register
            Star.Definition, FallSystem, AgainSystem,
            #endregion
            #region step-5 register
            Round.Definition, CatchSystem,
            #endregion
            #region step-6 register
            HudSystem,
            #endregion
            #region step-7 register
            MissSystem, RestartSystem,
            #endregion
        ]);
}
