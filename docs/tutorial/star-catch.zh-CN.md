# 第一个游戏：接星星

[English](star-catch.md) | **简体中文**

星星从天上落下来，你用篮子接住它们。一共八步：认识编辑器，写大约 150 行 C#，最后得到一个可以发给朋友的程序。

![做好的游戏](../images/tutorial/finished-zh.png)

需要 `icicle` 程序：从[发布页](https://github.com/icicle-game/icicle-engine/releases)下载，或者[从源码构建](../../README.zh-CN.md#快速开始)。最后一步还需要 .NET 11 SDK。写过一点 C# 会更轻松。

## 1. 新建项目，运行它

```bash
icicle new StarCatch --template 2d
icicle new Finished --example star-catch
icicle editor StarCatch
```

第一行新建你要做的项目。第二行复制一份做好的游戏，后面会用到它的图片和声音；哪里不对的时候，也可以拿它的代码对照。

编辑器打开后按**运行**（`F5`）：**游戏**面板里有一颗星星在转。再按一次 `F5` 停止。

## 2. 改一个数

左边的面板叫**层级**，列出场景里有什么，每一项都是一个**实体**。点一下 `star`。

右边的**检查器**显示这个实体由哪些**组件**组成：**变换**是它在哪里，**精灵**是它显示哪张图，**Spin** 是它转多快。前两个是引擎自带的，Spin 是这个游戏自己的，等一下就能看到它的代码。

把 Spin 下面的**速度**改成 `3`，按运行，星星转得更快了。停止，改回 `0.8`，按 `Ctrl+S` 保存场景。

![检查器里的星星](../images/tutorial/inspector-zh.png)

## 3. 移动篮子

把 `Finished/Assets/Sprites/basket.png` 复制到 `StarCatch/Assets/Sprites/`。编辑器会自己发现新文件。

然后用你的代码编辑器打开 `StarCatch/Src/Game.cs`。最上面的 `Spin` 就是第 2 步见到的组件：只有一个字段的 `struct`。下面的 `SpinSystem` 是一个**系统**：每一帧运行一次的函数，处理所有符合 `Query` 要求的实体。

篮子也需要这两样。在 `Spin` 下面加一个组件：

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

在 `Game` 类里，`SpinSystem` 下面加一个系统：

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

参数的类型说明系统要用到什么：玩家的输入、时间，以及每个带有 `Basket` 和 `Transform` 的实体。`Mut<Transform>` 表示它会修改 `Transform`。

`"move"` 是一个**动作**：先起名字，再把按键和摇杆绑上去。绑定写在 `CreatePlugin` 里，`"game",` 和 `register:` 之间：

<!-- code: Examples/StarCatch/Src/Game.cs#step-3 start -->

```csharp
startSync: static (ctx, _) =>
{
    var actions = ctx.World.Resource<InputActionsStore>();
    actions.Bind("move", [new KeyBinding("ArrowRight"), new KeyBinding("ArrowLeft", -1), new KeyBinding("KeyD"), new KeyBinding("KeyA", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
},
```

最后把这两样加到 `register` 列表末尾。没有写进列表的，引擎就不知道它存在：

<!-- code: Examples/StarCatch/Src/Game.cs#step-3 register -->

```csharp
Basket.Definition, MoveSystem,
```

保存文件。编辑器不用关，它会自动重新构建游戏；写错了的话，**控制台**面板会说明哪一行错在哪里。

现在来做篮子。在层级的空白处点右键，选**创建 ▸ 精灵**，然后在检查器里：

- 在最上面的名称框里改名为 `basket`；
- **纹理**选 `basket`；
- **尺寸**填 `2.4` 和 `1.6`；
- **位置**的 Y 填 `-4`；
- 点**添加组件**，选 `Basket`。

保存场景，按运行。篮子跟着方向键、`A` 和 `D`、手柄左摇杆移动。

![星星下面的篮子](../images/tutorial/basket-zh.png)

## 4. 让星星落下来

星星要知道自己落得多快。写在 `Basket` 下面：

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

在 `MoveSystem` 下面加两个系统：一个让星星下落，一个把落出屏幕的星星放回上面：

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

`after` 规定先后。`Rng` 给出随机数；回放同一局游戏时，给出的数也一样。

加到 `register` 列表末尾：

<!-- code: Examples/StarCatch/Src/Game.cs#step-4 register -->

```csharp
Star.Definition, FallSystem, AgainSystem,
```

回到编辑器，选中 `star`。**尺寸**改成 `1.2` 和 `1.2`，**位置**改成 `-4`、`5`、`0`，再添加组件 `Star`。然后按 `Ctrl+D` 创建两个副本，给每个副本一个位置和两个速度：

| 实体 | 位置 X | Spin 的速度 | Star 的速度 |
| --- | --- | --- | --- |
| `star` | -4 | 0.8 | 2 |
| `star-1` | 3 | -1.2 | 2.8 |
| `star-2` | 0 | 1.6 | 3.6 |

保存，按运行。三颗星星用三种速度落下，再从别的地方出现。星星怎么落由代码决定，有几颗、落多快由场景决定：想要第四颗，不用改代码。

## 5. 接住它们

这一步有声音。声音是一个**可选插件**：引擎的一部分，用到它的游戏才带上它。打开左上角的项目菜单（`StarCatch`），选**项目设置…**，启用**音频**。

新建文件夹 `StarCatch/Assets/Audio`，把 `Finished/Assets/Audio/catch.wav` 复制进去。

在 `Game.cs` 的 `using` 里加一行：

<!-- code: Examples/StarCatch/Src/Game.cs#step-5 using -->

```csharp
using Icicle.Audio;
```

篮子多一个字段，写在 `Speed` 下面：

<!-- code: Examples/StarCatch/Src/Game.cs#step-5 field -->

```csharp

/// <summary>Played when a star falls into it.</summary>
[IcicleField(AssetKind = "icicle.audio")]
public AssetHandle Sound;
```

属于某个实体的数据放在组件里。得分属于整局游戏，所以它是一个**资源**。写在 `Star` 下面：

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

接住星星的系统，写在 `AgainSystem` 下面：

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

离篮子一米以内的星星就算接住：它回到上面重新开始，得分加一，再发一条 `PlaySound` 消息播放声音。

加到 `register` 列表末尾：

<!-- code: Examples/StarCatch/Src/Game.cs#step-5 register -->

```csharp
Round.Definition, CatchSystem,
```

在编辑器里选中 `basket`，**Sound** 选 `catch`。保存，按运行，接一颗试试。

## 6. 显示得分

屏幕上的文字也是可选插件。在项目设置里启用**游戏界面**，然后在 `using` 里加上：

<!-- code: Examples/StarCatch/Src/Game.cs#step-6 using -->

```csharp
using Icicle.Text;
using Icicle.UI;
```

写在 `CatchSystem` 下面：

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

系统每一帧都描述整个界面，引擎只重画变了的部分。

加到 `register` 列表末尾：

<!-- code: Examples/StarCatch/Src/Game.cs#step-6 register -->

```csharp
HudSystem,
```

看得见的东西都由相机画出来，界面也有自己的相机。在层级里点右键，选**创建 ▸ 界面相机**，保存。没有它，文字就不会出现，编辑器的状态栏会说明原因。

按运行，得分显示在上方。

## 7. 会输，并且记住最高分

漏掉三颗，这一局就结束。最高分会保存下来，关掉程序也还在。游戏还需要两个数，写在 `Round` 的 `Caught` 下面：

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 fields -->

```csharp

/// <summary>Stars that fell past it.</summary>
public uint Missed;

/// <summary>The most stars caught in one round, today or before.</summary>
public uint Best;
```

在 `HudSystem` 里，`var text` 下面：

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 text -->

```csharp
text += $"    Missed {round.Missed} of {Lives}    Best {round.Best}";
if (round.Missed == Lives) text += "    Enter: play again";
```

在 `HudSystem` 下面加两个系统：一个数漏掉的星星，一个重新开始：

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

`GameClock` 让游戏的时间停下来：`Update` 里的系统暂停，`PostUpdate` 里的照常运行，所以界面还能用。`HostStorage` 替玩家保存小段文字，桌面上存成文件，网页上存在浏览器里。

绑定重新开始的键，写在 `actions.Bind("move", …)` 下面：

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 key -->

```csharp
actions.Bind("restart", [new KeyBinding("Enter"), new GamepadButtonBinding(GamepadButton.A)]);
```

游戏开始时读出最高分，写在 `register:` 上面：

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 load -->

```csharp
start: static async (ctx, _, cancel) =>
{
    var saved = await ctx.World.Resource<HostStorage>().GetAsync("best", cancel);
    if (uint.TryParse(saved, out var best)) ctx.World.SetResource(new Round { Best = best });
},
```

加到 `register` 列表末尾：

<!-- code: Examples/StarCatch/Src/Game.cs#step-7 register -->

```csharp
MissSystem, RestartSystem,
```

按运行，漏掉三颗星星，再按 `Enter` 重来一局。

## 8. 发给别人

```bash
icicle publish StarCatch --target desktop --profile split --out Release
```

也可以在编辑器菜单里选**发布项目…**。游戏就在新文件夹里，不需要编辑器，也不需要安装 .NET。把文件夹压缩后发出去就行。要在浏览器里玩，用 `--target web`，见[发布](../guides/publish.md)。

## 接下来

- 改一改：算三分的金色星星、背景音乐、越来越小的篮子。
- 看更大的游戏：[示例](../examples.md)都是完整的项目，每个有一个主题。
- 查资料：[手册](../README.zh-CN.md#查资料)列出全部组件、资源、系统和类型。
- 了解引擎：[各部分怎样配合](../concepts/ecs.md)。
