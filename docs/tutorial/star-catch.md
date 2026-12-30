# Your first game: Star Catch

**English** | [简体中文](star-catch.zh-CN.md)

Stars fall from the sky and you catch them with a basket. In eight steps you get to know the Editor, write about 150 lines of C#, and end with a program that you can send to a friend.

![The finished game](../images/tutorial/finished-en.png)

You need the `icicle` program, from the [releases](https://github.com/icicle-game/icicle-engine/releases) or [built from source](../../README.md#quick-start). The last step also needs the .NET 11 SDK. It helps to have written a little C# before.

## 1. Make a Project and run it

```bash
icicle new StarCatch --template 2d
icicle new Finished --example star-catch
icicle editor StarCatch
```

The first line makes the Project you will work in. The second makes a copy of the finished game: you take its picture and its sound later, and you can compare your code with its code whenever something does not work.

The Editor opens. Press **Play** (`F5`): a star turns in the **Game** panel. Press `F5` again to stop.

## 2. Change a number

The panel on the left, the **Hierarchy**, lists what is in the Scene. Everything in it is an **Entity**. Click `star`.

The **Inspector** on the right shows what the Entity is made of: its **Components**. `Transform` says where it is, `Sprite` which picture it shows, and `Spin` how fast it turns. The engine brings the first two. `Spin` belongs to this game, and you will see its code in a moment.

Set **Speed** under `Spin` to `3` and press Play. The star turns faster. Stop, set it back to `0.8`, and save the Scene with `Ctrl+S`.

![The star in the Inspector](../images/tutorial/inspector-en.png)

## 3. Move a basket

Copy `Finished/Assets/Sprites/basket.png` to `StarCatch/Assets/Sprites/`. The Editor notices the new file by itself.

Then open `StarCatch/Src/Game.cs` in your code editor. At the top is `Spin`, the Component from step 2: a `struct` with one field. Below it is a **System**, `SpinSystem`: a function that runs in every frame, for all Entities that have what its `Query` asks for.

The basket needs the same two things. Add a Component below `Spin`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-3 component -->

```csharp
/// <summary>What the player moves to the left and to the right.</summary>
[IcicleComponent("game.Basket")]
public partial struct Basket
{
    /// <summary>How fast it moves.</summary>
    [IcicleField(Unit = "m/s")]
    public float Speed = 9f;
}
```

Add a System inside the class `Game`, below `SpinSystem`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-3 system -->

```csharp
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
```

The types of the parameters say what the System works with: the player's input, the time, and every Entity with a `Basket` and a `Transform`. `Mut<Transform>` says that it changes the `Transform`.

`"move"` is an **action**, a name that keys and sticks are bound to. Bind it in `CreatePlugin`, between `"game",` and `register:`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-3 start -->

```csharp
startSync: static (ctx, _) =>
{
    var actions = ctx.World.Resource<InputActionsStore>();
    actions.Bind("move", [new KeyBinding("ArrowRight"), new KeyBinding("ArrowLeft", -1), new KeyBinding("KeyD"), new KeyBinding("KeyA", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
},
```

And add both to the end of the `register` list. What is not in it does not exist for the engine:

<!-- code: Examples/StarCatch/Src/Game.cs#step-3 register -->

```csharp
Basket.Definition, MoveSystem,
```

Save the file. The Editor builds the game again while it stays open; if something is wrong, the **Console** panel says what and in which line.

Now make the basket. Right-click an empty place in the Hierarchy and choose **Create ▸ Sprite**. In the Inspector:

- name it `basket` in the field at the top,
- pick `basket` as the **Texture**,
- set **Size** to `2.4` and `1.6`,
- set the Y of **Position** to `-4`,
- click **Add Component** and choose `Basket`.

Save the Scene and press Play. The basket follows the arrow keys, `A` and `D`, and the left stick of a gamepad.

![The basket under the star](../images/tutorial/basket-en.png)

## 4. Let the stars fall

A star needs to know how fast it falls. Below `Basket`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-4 component -->

```csharp
/// <summary>Falls, and starts again above the screen.</summary>
[IcicleComponent("game.Star")]
public partial struct Star
{
    /// <summary>How fast it falls.</summary>
    [IcicleField(Unit = "m/s")]
    public float Speed = 2f;
}
```

Below `MoveSystem`, one System that lets the stars fall and one that puts them back above the screen when they have left it:

<!-- code: Examples/StarCatch/Src/Game.cs#step-4 systems -->

```csharp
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
```

`after` puts them in order. `Rng` gives random numbers, and the same ones again when the same game is played back.

At the end of the `register` list:

<!-- code: Examples/StarCatch/Src/Game.cs#step-4 register -->

```csharp
Star.Definition, FallSystem, AgainSystem,
```

In the Editor, select `star`. Set its **Size** to `1.2` and `1.2` and its **Position** to `-4`, `5`, `0`, and add the Component `Star`. Now duplicate it twice with `Ctrl+D`, and give each copy a place and two speeds of its own:

| Entity | Position X | Speed under Spin | Speed under Star |
| --- | --- | --- | --- |
| `star` | -4 | 0.8 | 2 |
| `star-1` | 3 | -1.2 | 2.8 |
| `star-2` | 0 | 1.6 | 3.6 |

Save and press Play. Three stars fall at three speeds and come back at another place. The code says how a star falls, the Scene says how many there are and how fast: you can add a fourth without touching the code.

## 5. Catch them

This step plays a sound. Sound is an **optional Plugin**: a part of the engine that a game only carries when it uses it. Open the menu of the Project (`StarCatch`, at the top left), choose **Project Settings…**, and turn on **Audio**.

Make a folder `StarCatch/Assets/Audio` and copy `Finished/Assets/Audio/catch.wav` into it.

In `Game.cs`, add this to the `using` lines:

<!-- code: Examples/StarCatch/Src/Game.cs#step-5 using -->

```csharp
using Icicle.Audio;
```

The basket gets a second field, below `Speed`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-5 field -->

```csharp

/// <summary>Played when a star falls into it.</summary>
[IcicleField(AssetKind = "icicle.audio")]
public AssetHandle Sound;
```

Which star belongs to which Entity is the business of Components. The score belongs to the game as a whole, so it is a **Resource**. Below `Star`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-5 resource -->

```csharp
/// <summary>How the game stands.</summary>
[IcicleResource("game.Round")]
public partial struct Round
{
    /// <summary>Stars in the basket.</summary>
    public uint Caught;
}
```

And the System that catches. It goes below `AgainSystem`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-5 system -->

```csharp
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
```

A star within one meter of the basket is caught. It starts again, the score grows, and a `PlaySound` message asks for the sound.

At the end of the `register` list:

<!-- code: Examples/StarCatch/Src/Game.cs#step-5 register -->

```csharp
Round.Definition, CatchSystem,
```

In the Editor, select `basket` and pick `catch` as its **Sound**. Save, press Play, and catch one.

## 6. Show the score

Text on the screen is another optional Plugin. Turn on **Game UI** in the Project Settings, and add to the `using` lines:

<!-- code: Examples/StarCatch/Src/Game.cs#step-6 using -->

```csharp
using Icicle.Text;
using Icicle.UI;
```

Below `CatchSystem`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-6 system -->

```csharp
private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
    "game.hud",
    on: CoreSchedules.PostUpdate,
    run: static (Round round, UiRuntime ui) =>
    {
        var text = $"Stars {round.Caught}";
        ui.SetWindowUi("main", new UiNode
        {
            Key = "hud",
            Style = new UiStyle { AlignItems = AlignItems.Center, FlexDirection = FlexDirection.Column, Padding = Edges.All(20), Color = new UiColor(0.1, 0.12, 0.2, 1) },
            Children = [new UiNode { Key = "score", Text = new UiText(text, new TextStyle("ui", 26, 34, Weight: 600)) }],
        });
    });
```

The System describes the whole UI in every frame, and the engine draws again only what is different.

At the end of the `register` list:

<!-- code: Examples/StarCatch/Src/Game.cs#step-6 register -->

```csharp
HudSystem,
```

Everything you see is drawn by a camera, and the UI has one of its own. Right-click the Hierarchy, choose **Create ▸ UI Camera**, and save. Without it the text would be missing, and the status bar of the Editor would say why.

Press Play: the score is at the top.

## 7. Lose, and remember the best score

Three stars past the basket end the round. The best score is kept, also when the program is closed. The game needs two more numbers, below `Caught` in `Round`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 fields -->

```csharp

/// <summary>Stars that fell past it.</summary>
public uint Missed;

/// <summary>The most stars caught in one round, today or before.</summary>
public uint Best;
```

In `HudSystem`, below `var text`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 text -->

```csharp
text += $"    Missed {round.Missed} of {Lives}    Best {round.Best}";
if (round.Missed == Lives) text += "    Enter: play again";
```

Below `HudSystem`, one System that counts the misses and one that starts again:

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 systems -->

```csharp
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
```

`GameClock` stops the time of the game: the Systems in `Update` wait, those in `PostUpdate` go on, so the UI still works. `HostStorage` keeps small texts for the player, in a file on the desktop and in the browser's storage on the Web.

Bind the key to start again, below `actions.Bind("move", …)`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 key -->

```csharp
actions.Bind("restart", [new KeyBinding("Enter"), new GamepadButtonBinding(GamepadButton.A)]);
```

Read the best score when the game starts. This goes above `register:`:

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 load -->

```csharp
start: static async (ctx, _, cancel) =>
{
    var saved = await ctx.World.Resource<HostStorage>().GetAsync("best", cancel);
    if (uint.TryParse(saved, out var best)) ctx.World.SetResource(new Round { Best = best });
},
```

At the end of the `register` list:

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 register -->

```csharp
MissSystem, RestartSystem,
```

Press Play and let three stars fall. Press `Enter` for another round.

## 8. Give it away

```bash
icicle publish StarCatch --target desktop --profile split --out Release
```

Or choose **Publish Project…** in the Editor's menu. The game is in the new folder: it runs without the Editor and without .NET installed. Put the folder into a ZIP file and send it. For the browser, use `--target web`, see [Publishing](../guides/publish.md).

## Where to go from here

- Change it: a golden star that counts three, music, a basket that gets smaller.
- Read a bigger game: the [Examples](../examples.md) are complete Projects, each with one idea.
- Look something up: the [reference](../README.md#look-something-up) lists every Component, Resource, System and type.
- Understand the engine: [how the parts fit together](../concepts/ecs.md).
